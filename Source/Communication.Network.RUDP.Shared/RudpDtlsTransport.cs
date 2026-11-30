using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Org.BouncyCastle.Tls;
using SharedDisconnectReason = Communication.Shared.Connection.DisconnectReason;

namespace Communication.Network.RUDP;

/// <summary>
/// Adapter that puts BouncyCastle's DTLS <c>DatagramTransport</c> on top of the RUDP channel.
/// Feeds the channel's push-based <c>MessageReceived</c> into a queue that serves BC's
/// pull-based <c>Receive</c>, and drains BC-encoded records into channel sends
/// (ReliableOrdered by default).
/// </summary>
/// <remarks>
/// The handshake (synchronous thread) and the data phase (the wrapped channel's pump) share
/// the same queue — at any moment there is exactly one receive consumer. One record becomes
/// one wire message (large records are fragmented/reassembled by LiteNetLib's reliable channel).
/// </remarks>
internal class RudpDtlsTransport : DatagramTransport, IDisposable
{
    private const int DatagramLimit = 65_507; // max UDP datagram — record size cap

    private readonly RudpMessageChannel _channel;
    private readonly RudpTlsOptions _options;
    private readonly ArrayPool<byte> _bufferPool;
    private readonly ConcurrentQueue<(byte[] Buffer, int Length)> _inbound = new(); // pooled copies + true length — returned after Receive consumes them
    private readonly SemaphoreSlim _available = new(0);
    private readonly CancellationTokenSource _closing = new(); // wakes a parked pump on any close, even a repeat
    private readonly object _inboundGate = new(); // guards the queued-record accounting (R18)
    private volatile bool _closed;
    private int _pendingRecords; // records queued for decryption — a real counter, not a queue length guess (R18)
    private int _pendingBytes;
    private int _faulted; // 0 = healthy, 1 = failed closed (inbound cap exceeded)
    private int _disposed; // 0 = live, 1 = Dispose ran (idempotence guard)
    private long _lastFaultLogTick; // throttles repeated overflow logs (once per second)
    private Exception? _injectedReceiveFault; // test seam — the next Receive throws this instead of serving a record

    /// <summary>
    /// Delivery method to apply to the next sent record. The wrapped channel sets it right
    /// before <c>DtlsTransport.Send</c> and clears it under the same lock — relies on the send
    /// call chain being synchronous (handshake sends are always ReliableOrdered).
    /// </summary>
    private RudpDeliveryMethod? _nextDelivery;

    internal RudpDtlsTransport(RudpMessageChannel channel, RudpTlsOptions options)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _bufferPool = ArrayPool<byte>.Shared;
        _channel.MessageReceived += OnRecordReceived;
        _channel.TransportDisconnected += OnTransportDisconnected;
    }

    /// <summary>
    /// Test seam — a transport without channel wiring and with the given pool, so the queue and
    /// teardown paths (pooled-buffer return, accounting) can be driven deterministically without
    /// a peer or a receive pump (COM-PERF-002).
    /// </summary>
    internal RudpDtlsTransport(RudpTlsOptions options, ArrayPool<byte> bufferPool)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _bufferPool = bufferPool ?? throw new ArgumentNullException(nameof(bufferPool));
        _channel = null!; // never touched by the queue/teardown paths this seam exists for
    }

    public int GetReceiveLimit() => DatagramLimit;

    public int GetSendLimit() => DatagramLimit;

    /// <summary>Takes a received record. Returns 0 after the wait elapses with no data (BC's retransmit logic handles it); throws if closed.</summary>
    public int Receive(byte[] buf, int off, int len, int waitMillis)
        => Receive(buf.AsSpan(off, len), waitMillis);

    /// <summary>
    /// Span overload — the real implementation. Receive consumers (the handshake thread and
    /// the data pump) come through this path. <b>virtual is required</b>: the BC netstandard2.0
    /// build has no Span overload, so at compile time this does not bind as an interface
    /// implementation — when a .NET 6+ host loads the net6.0 BC build (with extra Span abstract
    /// members), a non-virtual method cannot be bound to the interface slot and
    /// TypeLoadException follows. Publishing it virtual satisfies both builds.
    /// </summary>
    public virtual int Receive(Span<byte> buffer, int waitMillis)
    {
        if (Interlocked.Exchange(ref _injectedReceiveFault, null) is { } injectedFault)
        {
            throw injectedFault; // test seam — the receive path fails exactly as a decryption/MAC failure would
        }

        while (true)
        {
            if (_inbound.TryDequeue(out (byte[] Buffer, int Length) record))
            {
                lock (_inboundGate)
                {
                    _pendingRecords--; // the record left the queue — its bytes no longer count against the cap
                    _pendingBytes -= record.Length; // true payload length, not the rented array size
                }

                int n = Math.Min(buffer.Length, record.Length);
                record.Buffer.AsSpan(0, n).CopyTo(buffer);
                _bufferPool.Return(record.Buffer); // consumer took what it needs — the pooled copy goes back
                return n;
            }

            if (_closed)
            {
                throw new IOException("The RUDP DTLS transport is closed.");
            }

            if (waitMillis == 0 || !_available.Wait(waitMillis))
            {
                return 0;
            }
        }
    }

    /// <summary>Sends one BC-encoded record through the channel. Throws if closed.</summary>
    public void Send(byte[] buf, int off, int len)
    {
        if (_closed)
        {
            throw new IOException("The RUDP DTLS transport is closed.");
        }

        // Path called by BC (netstandard build) — hands BC's internally reused buffer to the
        // channel as a Memory without copying. The channel (LiteNetLib) send completes
        // synchronously by copying, so by the time GetResult() returns the data has already
        // moved into the LiteNetLib packet (buffer lifetime satisfied). Removes the old
        // implementation's record.ToArray() double copy.
        // Shared per-method instance — the options object is the only per-record heap allocation
        // our own send path would otherwise add (BC's record buffers are outside our control).
        _channel.SendAsync(buf.AsMemory(off, len), SharedOptions(_nextDelivery ?? RudpDeliveryMethod.ReliableOrdered))
            .GetAwaiter()
            .GetResult();
    }

    /// <summary>
    /// Span overload — the path called by the net6.0 BC build. A Span has no owner, so copy
    /// into a pooled rental (zero allocations). Published virtual for the same reason as
    /// <see cref="Receive(Span{byte},int)"/> (BC dual-build compatibility).
    /// </summary>
    public virtual void Send(ReadOnlySpan<byte> record)
    {
        if (_closed)
        {
            throw new IOException("The RUDP DTLS transport is closed.");
        }

        byte[] packet = _bufferPool.Rent(record.Length);
        try
        {
            record.CopyTo(packet);
            _channel.SendAsync(packet.AsMemory(0, record.Length), SharedOptions(_nextDelivery ?? RudpDeliveryMethod.ReliableOrdered))
                .GetAwaiter()
                .GetResult();
        }
        finally
        {
            _bufferPool.Return(packet);
        }
    }

    /// <summary>Closes the transport. In-flight <c>Receive</c> waits release immediately as failed (the handshake-timeout abort path).</summary>
    public void Close()
    {
        // Signal first and unconditionally: a second Close (host-driven teardown after the peer
        // already closed) must still wake a pump that re-parked in between (R43).
        try
        {
            _closing.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        if (_closed)
        {
            return;
        }

        _closed = true;

        // Hand back every queued record's pooled buffer: after a close nothing will ever be served
        // from the queue, and at the cap that is up to MaxPendingRecords rentals stranded in the
        // pool (COM-PERF-002). `_closed` above already stops new enqueues, so this drain is final.
        lock (_inboundGate)
        {
            while (_inbound.TryDequeue(out (byte[] Buffer, int Length) leftover))
            {
                _pendingRecords--;
                _pendingBytes -= leftover.Length;
                _bufferPool.Return(leftover.Buffer);
            }
        }

        try
        {
            _available.Release(); // lets a waiter observe _closed
        }
        catch (ObjectDisposedException)
        {
            // Dispose ran between the _closed check and here (host teardown racing an event-driven
            // Close) — the semaphore is already gone, so there is no waiter left to wake.
        }
    }

    /// <summary>
    /// Closes the transport and disposes the wait semaphore. Deterministic cleanup of the only
    /// resource that can outlive a close (the semaphore) — after disposal, new waits
    /// (<see cref="WaitDataAsync"/> and the synchronous <c>Wait</c>) unwind with an exception;
    /// remaining waiters are already on a teardown path (pump exit, aborted handshake), so that
    /// exception serves as the intended termination signal. Double disposal and calls after
    /// Close are both harmless.
    /// </summary>
    public void Dispose()
    {
        // Idempotent: the pump's self-dispose and the host's teardown can both arrive, and the
        // second one must not walk a half-disposed pair of resources.
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Close();
        try
        {
            _closing.Cancel(); // release a pump parked on WaitDataAsync before the semaphore goes away
        }
        catch (ObjectDisposedException)
        {
        }

        _closing.Dispose();
        _available.Dispose();
    }

    /// <summary>The shared <see cref="RudpSendOptions"/> instance for a delivery method — the send path is per-record, so allocating here would be per-chunk garbage.</summary>
    internal static RudpSendOptions SharedOptions(RudpDeliveryMethod method) => method switch
    {
        RudpDeliveryMethod.Unreliable => RudpSendOptions.Unreliable,
        RudpDeliveryMethod.Sequenced => RudpSendOptions.Sequenced,
        RudpDeliveryMethod.ReliableUnordered => RudpSendOptions.ReliableUnordered,
        RudpDeliveryMethod.ReliableSequenced => RudpSendOptions.ReliableSequenced,
        _ => RudpSendOptions.ReliableOrdered,
    };

    /// <summary>Waits asynchronously for the next record arrival — wakes on both arrival and close.</summary>
    internal Task WaitDataAsync() => _available.WaitAsync(_closing.Token);

    /// <summary>
    /// Cancels the parked wait without closing the transport, so a caller can wake the pump and
    /// still send a close_notify afterwards (R45). Idempotent.
    /// </summary>
    internal void Wake()
    {
        try
        {
            _closing.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// Whether unconsumed raw records remain queued — the guard that keeps the pump from
    /// calling <c>DtlsTransport.Receive</c> on an empty queue. BC's Span-based receive can
    /// block (even at 0ms wait) until a complete record arrives, so an empty-queue call would
    /// hold the pump lock forever (= send deadlock).
    /// </summary>
    internal bool HasPendingData => !_inbound.IsEmpty;

    /// <summary>Whether the transport failed closed (inbound cap exceeded) — the receive pump exits on this flag instead of draining.</summary>
    internal bool IsFaulted => Volatile.Read(ref _faulted) != 0;

    /// <summary>Records currently queued for decryption — the real accounting behind <see cref="RudpTlsOptions.MaxPendingRecords"/>.</summary>
    internal int PendingRecordCount => Volatile.Read(ref _pendingRecords);

    /// <summary>Test seam — pushes a raw record through the same inbound path as the wire (overflow coverage).</summary>
    internal void InjectRecord(ReadOnlyMemory<byte> record) => OnRecordReceived(record);

    /// <summary>Test seam — the thread that dispatched the handshake (COM-PERF-003).</summary>
    internal int DispatchThreadId { get; set; }

    /// <summary>Test seam — the thread the handshake actually started on; must equal <see cref="DispatchThreadId"/> (no extra dedicated wrapper thread).</summary>
    internal int HandshakeStartThreadId { get; set; }

    /// <summary>Test seam — makes the next <see cref="Receive(Span{byte},int)"/> throw, so the receive-pump fail-closed path can be covered deterministically.</summary>
    internal void InjectReceiveFault(Exception error) => _injectedReceiveFault = error;

    /// <summary>Called by the wrapped channel's send under its lock — sets the delivery method applied to the next record.</summary>
    internal void SetNextDelivery(RudpDeliveryMethod? method) => _nextDelivery = method;

    private void OnRecordReceived(ReadOnlyMemory<byte> record)
    {
        bool overflow;
        lock (_inboundGate)
        {
            if (_closed || _faulted != 0)
            {
                return; // closed or already failed closed — a faulted transport ignores further records instead of growing
            }

            // The caps apply per record: enqueuing this one must not push the queue over either limit.
            overflow = _pendingRecords >= _options.MaxPendingRecords
                || _pendingBytes + record.Length > _options.MaxPendingBytes;
            if (!overflow)
            {
                _pendingRecords++;
                _pendingBytes += record.Length;

                // The payload is valid only inside the callback (IMessageChannel contract) — copy to
                // take ownership. Rent from the pool: this path runs on the polling thread and an
                // unpooled copy per record turns all inbound DTLS traffic into GC garbage (round-2 N-3).
                byte[] copy = _bufferPool.Rent(record.Length);
                record.Span.CopyTo(copy);
                _inbound.Enqueue((copy, record.Length));
            }
        }

        if (overflow)
        {
            // Fail-closed: the peer outran the decrypt pump — stop accepting records and disconnect
            // instead of buffering without bound. Notified outside the lock (the callback tears the
            // session down, which must never run while the queue lock is held).
            FailClosed(record.Length);
            return;
        }

        try
        {
            _available.Release();
        }
        catch (ObjectDisposedException)
        {
            // Disposal race window (Dispose between the closed check and Release) — quietly dropped with the late record.
        }
    }

    /// <summary>
    /// Stops accepting records and reports the overflow as a transport disconnect
    /// (<see cref="SharedDisconnectReason.FlowControl"/>) exactly once, then closes the
    /// transport so the receive pump exits (R18).
    /// </summary>
    private void FailClosed(int recordLength)
    {
        if (Interlocked.Exchange(ref _faulted, 1) != 0)
        {
            return; // exactly one notification per transport
        }

        // The cause must reach Session.Disconnected: the pipeline's flow-control path always
        // carries an InvalidOperationException, and whichever producer latches first decides the
        // exception the session publishes — a transport-origin disconnect without one would
        // downgrade the contract to null.
        InvalidOperationException cause = new(
            $"RUDP DTLS inbound queue exceeded its cap ({_options.MaxPendingRecords} records / {_options.MaxPendingBytes} bytes, next record {recordLength} bytes); disconnecting (flow control, fail-closed).");

        long now = DateTime.UtcNow.Ticks;
        long last = Interlocked.Read(ref _lastFaultLogTick);
        if (now - last >= TimeSpan.TicksPerSecond && Interlocked.CompareExchange(ref _lastFaultLogTick, now, last) == last)
        {
            Trace.TraceError(cause.Message);
        }

        try
        {
            Close(); // releases the wait so the pump wakes up, then observes IsFaulted and exits
        }
        catch (ObjectDisposedException)
        {
            return; // already torn down locally — the dispose path owns the notification
        }

        _channel.NotifyTransportDisconnected(SharedDisconnectReason.FlowControl, cause);
    }

    private void OnTransportDisconnected(SharedDisconnectReason _, Exception? __) => Close();
}
