using System;
using System.Buffers;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Channels;
using Org.BouncyCastle.Tls;
using SharedDisconnectReason = Communication.Shared.Connection.DisconnectReason;

namespace Communication.Network.RUDP;

/// <summary>
/// Wrapper over the plaintext channel once the DTLS session is established — sends build
/// records via <c>DtlsTransport.Send</c>, and an async pump decrypts records and raises
/// <see cref="MessageReceived"/>. Apps see only <c>IMessageChannel</c>, so BouncyCastle types
/// never leak into the public surface (ADR 0007 hiding pattern).
/// </summary>
/// <remarks>
/// <b>Threading</b>: BC's <c>DtlsTransport</c> is not thread-safe — sends, pump receives, and
/// Close are serialized under a single lock. The pump is an async task that costs nothing
/// while idle (not one thread per connection). Decryption happens on this pump, not the
/// polling thread — the single polling thread never gets monopolized by crypto work.
/// </remarks>
internal sealed class RudpTlsChannel : IMessageChannel, IRudpTransportEvents
{
    private const int MaxRecordSize = 65_507; // matches RudpDtlsTransport's datagram cap
    private const int PumpBufferSize = 32 * 1024; // decrypted record buffer — TLS plaintext is <= 16,384B
    private const int MaxRecordPlaintext = 16_384; // TLS spec record plaintext cap (compressed length, uint16)
    private const int EnvelopeSize = 3; // [flags(1)][len(2)] — internal envelope for chunking/boundary preservation
    private const int ChunkDataSize = MaxRecordPlaintext - EnvelopeSize;
    private const byte FlagStart = 0x01; // this record starts a message
    private const byte FlagEnd = 0x02; // this record ends a message (Start|End for a single-record message)

    private readonly RudpMessageChannel _inner;
    private readonly RudpDtlsTransport _transport;
    private readonly DtlsTransport _dtls;
    private readonly int _maxMessageLength; // receive reassembly cap — from RudpTlsOptions (bounded near MaxFrameLength)
    private readonly object _gate = new(); // BC connection state — send and receive must not interleave inside one record
    private readonly object _sendGate = new(); // message atomicity: records of one message stay contiguous
    private static readonly System.Threading.AsyncLocal<bool> InReceivePumpFlag = new();
    private readonly Task _pump;
    private int _disposed;
    private int _pumpFailed; // 0 = healthy, 1 = the receive pump already failed closed

    private static bool InReceivePump => InReceivePumpFlag.Value;

    internal RudpTlsChannel(RudpMessageChannel inner, RudpDtlsTransport transport, DtlsTransport dtls, int maxReassembledMessageLength)
    {
        _maxMessageLength = maxReassembledMessageLength;
        _inner = inner;
        _transport = transport;
        _dtls = dtls;
        _inner.TransportDisconnected += OnInnerDisconnected;
        _pump = Task.Run(PumpAsync);
    }

    /// <summary>Connection state as seen by the transport — <c>true</c> only if the wrapper is not disposed and the inner channel is alive.</summary>
    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && _inner.IsConnected;

    /// <summary>
    /// Received-message notification (decrypted plaintext). Raised on the pump task; the
    /// payload is valid only inside the callback.
    /// </summary>
    public event Action<ReadOnlyMemory<byte>>? MessageReceived;

    /// <summary>Re-exposes the inner channel's peer disconnect — <see cref="RudpSession"/> subscribes to this.</summary>
    internal event Action<SharedDisconnectReason, Exception?>? TransportDisconnected;

    /// <summary>
    /// Sends a single payload with the given delivery method — wrapped into DTLS records and
    /// put on the inner channel. Adds record overhead (roughly 13–29 bytes). Messages over
    /// 16,381 bytes travel only as <see cref="RudpDeliveryMethod.ReliableOrdered"/>
    /// (multi-record chunking + receive reassembly) — other methods are rejected up front,
    /// per the existing MTU-guard philosophy.
    /// </summary>
    /// <exception cref="ArgumentException">Empty payload, or a payload over the chunking cap sent with a non-chunkable method.</exception>
    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, SendOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Faulted(new OperationCanceledException(cancellationToken));
        }

        if (Volatile.Read(ref _disposed) != 0)
        {
            return Faulted(new InvalidOperationException("Cannot send: the channel is disposed."));
        }

        if (payload.Length == 0)
        {
            return Faulted(new ArgumentException("Empty payloads cannot be sent.", nameof(payload)));
        }

        RudpDeliveryMethod method = (options as RudpSendOptions)?.DeliveryMethod ?? RudpDeliveryMethod.ReliableOrdered;

        // Chunking only works over an ordered stream — the only delivery where reassembly
        // cannot desynchronize. Unreliable/sequenced methods must respect the single-record
        // cap (same contract as the existing MTU pre-rejection).
        if (payload.Length > ChunkDataSize && method != RudpDeliveryMethod.ReliableOrdered)
        {
            return Faulted(new ArgumentException(
                $"Delivery method {method} cannot be chunked; the payload must be at most {ChunkDataSize} bytes (got {payload.Length}). " +
                $"Send larger messages with {nameof(RudpDeliveryMethod.ReliableOrdered)}."));
        }

        try
        {
            lock (_sendGate)
            {
                // The dtls.Send → transport.Send call chain is synchronous — setting/clearing
                // inside the lock means every record of this message carries exactly this
                // delivery method (no silent reliability swap).
                _transport.SetNextDelivery(method);

                // The chunk buffer is rented once per call (16,384B = an exact pool bucket) —
                // no per-chunk allocation. _dtls.Send is synchronous, so BC has consumed the
                // data before the lock exits (returning is safe).
                byte[]? record = null;
                int written = 0; // high-water mark of plaintext bytes written into the record
                try
                {
                    for (int offset = 0; offset < payload.Length; offset += ChunkDataSize)
                    {
                        int take = Math.Min(ChunkDataSize, payload.Length - offset);

                        // The start bit goes on the first chunk only; the end bit defaults on
                        // and is cleared on non-final chunks — initializing it to 0 for offset>0
                        // would erase End on the last chunk too, leaving reassembly waiting forever.
                        byte flags = (byte)((offset == 0 ? FlagStart : 0) | FlagEnd);
                        if (offset + take < payload.Length)
                        {
                            flags &= unchecked((byte)~FlagEnd); // not the last chunk yet
                        }

                        record ??= ArrayPool<byte>.Shared.Rent(EnvelopeSize + ChunkDataSize);
                        record[0] = flags;
                        record[1] = (byte)(take >> 8);
                        record[2] = (byte)take;
                        payload.Span.Slice(offset, take).CopyTo(record.AsSpan(EnvelopeSize));
                        if (EnvelopeSize + take > written)
                        {
                            written = EnvelopeSize + take;
                        }

                        // Hold the BC gate per record, not per message: the receive pump can then
                        // interleave between records instead of stalling for the whole send (N-5a).
                        lock (_gate)
                        {
                            _dtls.Send(record, 0, EnvelopeSize + take);
                        }
                    }
                }
                finally
                {
                    _transport.SetNextDelivery(null);
                    if (record is not null)
                    {
                        // The chunk buffer holds plaintext — clear it before pooling so the next
                        // renter never sees another session's message contents (R27). Clear only the
                        // span this send wrote: clearing the whole 16KB pooled bucket per message
                        // cost a fixed 16KB memset for a 100-byte payload (R33).
                        Array.Clear(record, 0, written);
                        ArrayPool<byte>.Shared.Return(record);
                    }
                }
            }

            return default;
        }
        catch (Exception e)
        {
            return Faulted(e);
        }
    }

    /// <summary>
    /// Sends close_notify to signal a graceful close (reliable channel — the peer receives it),
    /// then tears down the inner channel. Repeat calls are ignored.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Wake the pump BEFORE joining it, and wake it without closing the transport: closing here
        // would make the close_notify below unsendable, silently dropping the graceful-close
        // contract (R44/R45).
        _transport.Wake();

        // Bounded join so the pump returns its 32KB pooled plaintext buffer (R43), skipped when the
        // caller *is* the pump (FailProtocol disposes from inside it).
        if (!InReceivePump && _pump is { } pumpTask)
        {
            try
            {
                pumpTask.Wait(TimeSpan.FromSeconds(1));
            }
            catch
            {
                // A faulty pump must not block teardown.
            }
        }

        try
        {
            // Try-lock: a dispose triggered from the shared polling thread (remote disconnect) must
            // not wait for a send in progress. If the gate is busy the BC close is skipped — closing
            // the transport below aborts any pending send anyway (N-5b).
            if (Monitor.TryEnter(_gate, TimeSpan.Zero))
            {
                try
                {
                    _dtls.Close();
                }
                finally
                {
                    Monitor.Exit(_gate);
                }
            }
        }
        catch
        {
            // A close_notify failure toward an already-dead peer must not block cleanup.
        }

        _transport.Close(); // wake the pump — the next Receive fails and the pump exits
        _inner.Dispose(); // reclaims the slot + (client) teardown down to the host
        _transport.Dispose(); // disposes the wait semaphore too — a late pump wait fails immediately instead of hanging
    }

    /// <summary>Proxy for latch consumption right after subscribing — a disconnect at the session-creation window is not lost.</summary>
    bool IRudpTransportEvents.TryConsumeLatchedDisconnect(out SharedDisconnectReason reason, out Exception? exception)
        => ((IRudpTransportEvents)_inner).TryConsumeLatchedDisconnect(out reason, out exception);

    /// <summary>Test seam — the DTLS transport under this wrapper (raw record injection for fail-closed coverage).</summary>
    internal RudpDtlsTransport TransportForTests => _transport;

    /// <summary>Proxy for adding a session subscription — attaches to the inner event.</summary>
    void IRudpTransportEvents.AddTransportDisconnectedHandler(Action<SharedDisconnectReason, Exception?> handler)
        => TransportDisconnected += handler;

    private void OnInnerDisconnected(SharedDisconnectReason reason, Exception? exception)
    {
        TransportDisconnected?.Invoke(reason, exception);
        _transport.Close(); // do not send close_notify to a dead peer — just close the transport immediately (the pump exits here too)
    }

    private async Task PumpAsync()
    {
        InReceivePumpFlag.Value = true; // lets Dispose detect a self-join across async continuations

        // Pooled receive buffer (R21) — `_dtls.Receive` writes *decrypted plaintext* here, so it is
        // cleared before returning to the pool (R27). Do not drop that clearing.
        // 32KB covers a full TLS record plaintext (16,384B) with headroom. The old 65,507B
        // reservation was ~2x the real need and stayed resident for the session's lifetime (N-4).
        byte[] buffer = ArrayPool<byte>.Shared.Rent(PumpBufferSize);
        try
        {
            while (Volatile.Read(ref _disposed) == 0 && !_transport.IsFaulted)
            {
                try
                {
                    // The wait belongs inside the try: a closed/disposed transport, or a decryption
                    // failure on the next receive, must take the same fail-closed path (R16).
                    await _transport.WaitDataAsync().ConfigureAwait(false); // arrival or close signal — costs nothing while waiting

                    // Receive only while raw records remain queued — calling into an empty queue
                    // triggers BC's indefinite receive block (holding the pump lock → send
                    // deadlock). The semaphore signal and the queue remainder can skew in time.
                    // A faulted transport (inbound cap exceeded) ends the pump instead of draining.
                    while (_transport.HasPendingData && !_transport.IsFaulted)
                    {
                        int n;
                        lock (_gate)
                        {
                            n = _dtls.Receive(buffer, 0, buffer.Length, 0);
                        }

                        if (n <= 0)
                        {
                            break; // BC hasn't consumed it yet — retry on the next arrival signal
                        }

                        try
                        {
                            ProcessRecord(buffer, n); // unwraps the envelope ([flags][len][data]) to restore message boundaries
                        }
                        catch (Exception e)
                        {
                            // A subscriber exception that killed the pump would silently lose all
                            // later receives — isolate and continue (same principle as the polling path).
                            Trace.TraceError($"RUDP TLS receive handler exception — isolated, continuing: {e}");
                        }
                    }
                }
                catch (Exception e)
                {
                    // A dead receive pump behind a session that still reports connected would lose
                    // every later record without any notification — fail closed instead (R16).
                    FailReceivePump(e);
                    return;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true); // holds decrypted plaintext — never hand it to another renter
        }
    }

    /// <summary>
    /// Terminal receive-pump failure (transport closed, or a record that could not be decrypted).
    /// Signals the disconnect once so the session ends instead of staying "connected" with a dead
    /// receive path; a local <see cref="Dispose"/> and the transport's own fail-closed path
    /// already notify, so they are left alone.
    /// </summary>
    private void FailReceivePump(Exception error)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return; // a local Dispose already notified the session — do not notify twice
        }

        if (_transport.IsFaulted)
        {
            return; // the transport already failed closed (inbound cap exceeded, FlowControl notified)
        }

        if (Interlocked.Exchange(ref _pumpFailed, 1) != 0)
        {
            return; // exactly one fail-closed notification
        }

        Trace.TraceError($"RUDP TLS receive pump failed — closing the channel (fail-closed): {error}");

        try
        {
            TransportDisconnected?.Invoke(SharedDisconnectReason.Error, error);
        }
        finally
        {
            _transport.Close(); // stop the receive path for good — the pump is exiting
        }
    }

    // netstandard2.1 lacks ValueTask.FromException (.NET 5+) — build a faulted ValueTask via a Task.
    private static ValueTask Faulted(Exception error) => new(Task.FromException(error));

    /// <summary>Reassembly state — the receive-side counterpart of the sender's chunking envelope. Touched only by the pump thread.</summary>
    private byte[]? _pendingMessage; // null = not assembling
    private int _pendingLength;

    /// <summary>
    /// Unwraps one decrypted record's envelope ([flags(1)][len(2)][data]) — single records
    /// raise immediately; multi-chunk messages raise after reassembly. The sender always
    /// attaches the envelope, so two well-behaved peers never desynchronize.
    /// </summary>
    private void ProcessRecord(byte[] record, int length)
    {
        if (length < EnvelopeSize)
        {
            FailProtocol($"Record shorter than the envelope ({length} bytes)");
            return;
        }

        byte flags = record[0];
        int declared = (record[1] << 8) | record[2];
        if (declared != length - EnvelopeSize)
        {
            FailProtocol($"Envelope length mismatch (declared {declared}, actual {length - EnvelopeSize})");
            return;
        }

        bool start = (flags & FlagStart) != 0;
        bool end = (flags & FlagEnd) != 0;

        if (start)
        {
            _pendingMessage = null; // discard any in-flight assembly — impossible over an ordered stream (defense)
            _pendingLength = 0;

            if (declared == 0)
            {
                FailProtocol("Empty message"); // the sender never produces this — treat as a violation
                return;
            }

            if (end)
            {
                Deliver(record.AsMemory(EnvelopeSize, declared));
                return;
            }

            _pendingMessage = new byte[declared];
            Buffer.BlockCopy(record, EnvelopeSize, _pendingMessage, 0, declared);
            _pendingLength = declared;
            return;
        }

        // continuation chunk
        if (_pendingMessage is null || _pendingLength == 0)
        {
            return; // chunk without a start — discard (impossible on a reliable stream; tamper defense)
        }

        if ((long)_pendingLength + declared > _maxMessageLength)
        {
            FailProtocol($"Reassembly cap exceeded ({_pendingLength + declared} bytes)");
            return;
        }

        if (_pendingLength + declared > _pendingMessage.Length)
        {
            int grown = Math.Min(_maxMessageLength, Math.Max(_pendingMessage.Length * 2, _pendingLength + declared));
            byte[] resized = new byte[grown];
            Buffer.BlockCopy(_pendingMessage, 0, resized, 0, _pendingLength);
            _pendingMessage = resized;
        }

        Buffer.BlockCopy(record, EnvelopeSize, _pendingMessage, _pendingLength, declared);
        _pendingLength += declared;

        if (end)
        {
            byte[] message = _pendingMessage!;
            int messageLength = _pendingLength;
            _pendingMessage = null;
            _pendingLength = 0;
            Deliver(message.AsMemory(0, messageLength));
        }
    }

    private void Deliver(ReadOnlyMemory<byte> message)
    {
        MessageReceived?.Invoke(message); // the payload is valid only inside the callback (IMessageChannel contract)
    }

    /// <summary>Envelope violation — fail-closed. Closes the channel so the session observes the disconnect (same principle as the TCP framer).</summary>
    private void FailProtocol(string cause)
    {
        Trace.TraceError($"RUDP TLS message envelope violation — disposing the channel (fail-closed): {cause}");
        Dispose();
    }
}
