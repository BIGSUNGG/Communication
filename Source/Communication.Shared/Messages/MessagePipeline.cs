using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Channels;
using Communication.Shared.Connection;
using Communication.Shared.Framing;
using Communication.Shared.Observability;
using Communication.Shared.Streaming;
using Communication.Shared.Threading;

namespace Communication.Shared.Messages;

/// <summary>
/// Shared message ↔ wire path: send queue, backpressure, serialization, (framing),
/// receive, and dispatch. Does not handle connect/accept, reconnection, or keep-alive —
/// the owner (session) tears down the channel.
/// </summary>
public sealed class MessagePipeline : IDisposable
{
    private readonly IByteChannel? _byteChannel;
    private readonly IMessageChannel? _messageChannel;
    private readonly IMessageConverter _converter;
    private readonly IMessageHandler _handler;
    private readonly MessageQueueOptions _options;
    private readonly SemaphoreSlim _sendSlots;
    private readonly SemaphoreSlim _receiveSlots;
    private readonly SendQueue _sendQueue;
    private readonly int _priorityLevels;
    private readonly Dictionary<string, CategoryBudget>? _categoryBudgets;
    private readonly bool _budgetMode; // the message size must be known before enqueueing
    private readonly bool _compressionEnabled;
    private readonly int _compressionThreshold;
    private readonly int _maxDecompressedFrameBytes;
    private readonly PooledBufferWriter _sendScratch = new();     // compression staging when the payload was not serialized at enqueue
    private readonly PooledBufferWriter _compressedScratch = new(); // compressed output, reused by the send thread
    private readonly BufferWriterStream _compressedSink;            // Brotli writes into _compressedScratch through this
    private readonly ConcurrentQueue<object> _receiveQueue = new();
    private readonly SignalGate _sendGate = new();
    private readonly SignalGate _dispatchGate = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly LengthPrefixFrameReader? _frameReader;
    private readonly SemaphoreSlim? _wireGate;      // serialises stream frames with the message batch write
    private readonly StreamMultiplexer? _streams;   // null = streaming disabled (default)
    private readonly ReceiveRateLimiter? _receiveLimiter; // null = inbound rate limit off (default)
    private readonly List<PendingSend> _batch = new();
    private int _started;              // Start-once guard
    private int _stopped;              // 0 = running, 1 = stopped
    private int _disposed;             // Dispose-once guard — cleanup must run even if the disconnect notification set _stopped first
    private int _notifiedDisconnect;   // disconnect event fires at most once
    private int _pendingReceives;      // messages held while waiting for a dispatch slot — bounds accumulation on the message-channel path
    private long _sentCount;
    private long _sendFailedCount;
    private long _droppedCount;
    private long _receivedCount;
    private long _compressedSendCount;
    private long _decompressedReceiveCount;
    private long _pendingSendBytes;    // serialized bytes reserved by MaxPendingBytes — always 0 when the budget is unset
    private int _pendingSendMessages;  // queued but not yet written or isolated — basis for the pending_messages gauge
    private long _pendingReceiveBytes; // bytes held in the dispatch queue — the byte counterpart of MaxPendingMessages

    /// <summary>Pipeline over a byte-stream channel (length-prefix framing + coalesced sends).</summary>
    public MessagePipeline(IByteChannel channel, IMessageConverter converter, IMessageHandler handler, MessageQueueOptions? options = null)
    {
        _byteChannel = channel ?? throw new ArgumentNullException(nameof(channel));
        _converter = converter ?? throw new ArgumentNullException(nameof(converter));
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _options = options ?? new MessageQueueOptions();
        _sendSlots = new SemaphoreSlim(_options.MaxPendingMessages, _options.MaxPendingMessages);
        _receiveSlots = new SemaphoreSlim(_options.MaxPendingMessages, _options.MaxPendingMessages);
        _sendQueue = new SendQueue(_options.PriorityLevels, _options.PriorityAntiStarvationBurst);
        _priorityLevels = _options.PriorityLevels;
        _categoryBudgets = BuildCategoryBudgets(_options.CategoryByteBudgets);
        _budgetMode = _options.MaxPendingBytes is not null || _categoryBudgets is not null;
        _compressionEnabled = _options.CompressionEnabled;
        _compressionThreshold = _options.CompressionThresholdBytes;
        _maxDecompressedFrameBytes = _options.MaxDecompressedFrameBytes;
        _receiveLimiter = _options.ReceiveRateLimit is { } rateLimit ? new ReceiveRateLimiter(rateLimit) : null;
        _compressedSink = new BufferWriterStream(_compressedScratch);
        _frameReader = new LengthPrefixFrameReader(channel, _options.FrameTimeout, _options.MaxFrameLength, _options.InitialReceiveBufferSize, _options.IdleTimeout);

        if (_options.Streams is { } streamOptions)
        {
            // One gate for both writers: a message batch and a stream frame must never interleave on the
            // wire. Allocated only when streaming is on, so the default path carries no extra lock.
            _wireGate = new SemaphoreSlim(1, 1);
            _streams = new StreamMultiplexer(
                channel,
                streamOptions,
                _wireGate,
                _cts.Token,
                e => RequestDisconnect(DisconnectReason.Error, e),
                RaiseStreamOpened);
        }
    }

    /// <summary>Pipeline over a message-oriented channel (no framing, e.g. RUDP).</summary>
    public MessagePipeline(IMessageChannel channel, IMessageConverter converter, IMessageHandler handler, MessageQueueOptions? options = null)
    {
        _messageChannel = channel ?? throw new ArgumentNullException(nameof(channel));
        _converter = converter ?? throw new ArgumentNullException(nameof(converter));
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _options = options ?? new MessageQueueOptions();
        _sendSlots = new SemaphoreSlim(_options.MaxPendingMessages, _options.MaxPendingMessages);
        _receiveSlots = new SemaphoreSlim(_options.MaxPendingMessages, _options.MaxPendingMessages);
        _sendQueue = new SendQueue(_options.PriorityLevels, _options.PriorityAntiStarvationBurst);
        _priorityLevels = _options.PriorityLevels;
        _categoryBudgets = BuildCategoryBudgets(_options.CategoryByteBudgets);
        _budgetMode = _options.MaxPendingBytes is not null || _categoryBudgets is not null;
        _compressionEnabled = _options.CompressionEnabled;
        _compressionThreshold = _options.CompressionThresholdBytes;
        _maxDecompressedFrameBytes = _options.MaxDecompressedFrameBytes;
        _receiveLimiter = _options.ReceiveRateLimit is { } rateLimit ? new ReceiveRateLimiter(rateLimit) : null;
        _compressedSink = new BufferWriterStream(_compressedScratch);

        // A message channel has no length prefix, so there is nowhere to carry the compressed flag —
        // silently sending raw bytes would look like compression was on. Refuse the configuration instead.
        if (_compressionEnabled)
        {
            throw new ArgumentException(
                "Payload compression needs the byte-stream framing (length prefix) — it cannot be enabled on a message-channel pipeline such as RUDP.",
                nameof(options));
        }

        // A message channel has no length prefix either, so a stream frame could not be marked as one —
        // every message's bytes would have to change. Refuse instead of pretending the feature works.
        if (_options.Streams is not null)
        {
            throw new ArgumentException(
                "The stream channel needs the byte-stream framing (length prefix) — it is not supported on a message-channel pipeline such as RUDP. Use a byte-stream transport (TCP or IPC).",
                nameof(options));
        }
    }

    /// <summary>Raised at most once when the receive loop or a channel error detects a disconnect. No reconnection is attempted.</summary>
    public event Action<DisconnectReason, Exception?>? Disconnected;

    /// <summary>
    /// Raised on the receive loop when the peer opens a stream. Active only when streaming is configured
    /// (<see cref="MessageQueueOptions.Streams"/>); a peer-opened stream that nobody reads simply stalls
    /// once its window is full — the receiver's memory stays bounded by
    /// <see cref="Streaming.StreamOptions.InitialWindowBytes"/>. Subscriber exceptions are isolated.
    /// </summary>
    public event EventHandler<StreamOpenedEventArgs>? StreamOpened;

    /// <summary>
    /// Opens a flow-controlled stream to the peer and returns its handle. Writes bypass the message send
    /// queue: each chunk is framed and written directly, sharing a wire gate with the send loop.
    /// </summary>
    /// <param name="route">Application-defined label; the peer's <see cref="Streaming.StreamOptions.AllowedRoutes"/> decides whether it accepts.</param>
    /// <param name="options">Optional per-stream limits — they may only tighten the pipeline's policy.</param>
    /// <param name="cancellationToken">Cancels the open (an open whose frame was already written leaves the stream open; abort it explicitly).</param>
    /// <exception cref="NotSupportedException">Streaming is not configured on this pipeline.</exception>
    public Task<IStreamHandle> OpenStreamAsync(string route, StreamOptions? options = null, CancellationToken cancellationToken = default)
    {
        StreamMultiplexer? streams = _streams;
        if (streams is null)
        {
            return Task.FromException<IStreamHandle>(new NotSupportedException(
                "Streaming is not enabled on this pipeline — set MessageQueueOptions.Streams to use it."));
        }

        if (Volatile.Read(ref _stopped) != 0)
        {
            return Task.FromException<IStreamHandle>(new InvalidOperationException("Cannot open a stream: the pipeline has stopped."));
        }

        return OpenStreamCoreAsync(streams, route, options, cancellationToken);
    }

    private static async Task<IStreamHandle> OpenStreamCoreAsync(
        StreamMultiplexer streams,
        string route,
        StreamOptions? options,
        CancellationToken cancellationToken)
        => await streams.OpenAsync(route, options, cancellationToken).ConfigureAwait(false);

    /// <summary>Raises <see cref="StreamOpened"/>, isolating throwing subscribers so one cannot stall the connection.</summary>
    private void RaiseStreamOpened(StreamOpenedEventArgs args)
    {
        EventHandler<StreamOpenedEventArgs>? subscribers = StreamOpened;
        if (subscribers is null)
        {
            return;
        }

        foreach (Delegate subscriber in subscribers.GetInvocationList())
        {
            try
            {
                ((EventHandler<StreamOpenedEventArgs>)subscriber)(this, args);
            }
            catch (Exception e)
            {
                Trace.TraceError($"StreamOpened subscriber exception — isolated, continuing: {e}");
            }
        }
    }

    /// <summary>
    /// Raised when a single outbound message is isolated instead of sent (serialization failure, an
    /// empty/over-limit payload, or a transport refusal such as peer queue saturation). The session
    /// stays connected; only that message is dropped. Without this event a fire-and-forget
    /// <see cref="SendAsync"/> failure is invisible to the application.
    /// </summary>
    public event EventHandler<SendFailureEventArgs>? SendFailed;

    /// <summary>Messages successfully handed to the transport (both send paths).</summary>
    public long SentCount => Interlocked.Read(ref _sentCount);

    /// <summary>
    /// Test seam: runs on the send loop at the instant a flush promise completes, before the resumed
    /// caller can observe anything. Pins the ARCH-003 contract that the send is already counted.
    /// </summary>
    internal Action? BeforeFlushCompletes { get; set; }

    /// <summary>Messages isolated instead of sent — see <see cref="SendFailed"/>.</summary>
    public long SendFailedCount => Interlocked.Read(ref _sendFailedCount);

    /// <summary>Received messages rejected before dispatch (over limit, flow control, deserialize failure).</summary>
    public long DroppedCount => Interlocked.Read(ref _droppedCount);

    /// <summary>Messages deserialized and dispatched to the handler (both receive paths).</summary>
    public long ReceivedCount => Interlocked.Read(ref _receivedCount);

    /// <summary>Payloads sent compressed (compression enabled, result smaller, at or above the threshold).</summary>
    public long CompressedSendCount => Interlocked.Read(ref _compressedSendCount);

    /// <summary>Compressed payloads decompressed before deserialization.</summary>
    public long DecompressedReceiveCount => Interlocked.Read(ref _decompressedReceiveCount);

    /// <summary>Messages queued for sending but not yet written to the transport or isolated.</summary>
    public long PendingMessages => Volatile.Read(ref _pendingSendMessages);

    /// <summary>
    /// Serialized payload bytes queued for sending but not yet written to the transport or isolated.
    /// Always <c>0</c> unless <see cref="MessageQueueOptions.MaxPendingBytes"/> is set (the size of a queued
    /// message is only known when the budget forces serialization at enqueue time).
    /// </summary>
    public long PendingBytes => Interlocked.Read(ref _pendingSendBytes);

    /// <summary>Transport label used only for metric tags (<c>tcp</c>/<c>rudp</c>/<c>ipc</c>) — <c>null</c> for a standalone pipeline.</summary>
    public string? Transport { get; set; }

    /// <summary>Session label used only for metric tags — set by a session, <c>null</c> for a standalone pipeline.</summary>
    public string? SessionId { get; set; }

    /// <summary>Connection state as observed by the transport layer.</summary>
    public bool IsChannelConnected => _byteChannel?.IsConnected ?? _messageChannel!.IsConnected;

    /// <summary>Starts the send and receive loops. Call exactly once.</summary>
    /// <exception cref="InvalidOperationException">The pipeline has already been started.</exception>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("Start can only be called once.");
        }

        if (_byteChannel != null)
        {
            _ = Task.Run(SendLoopByteAsync);
            _ = Task.Run(ReceiveLoopByteAsync);
        }
        else
        {
            _ = Task.Run(SendLoopMessageAsync);
            _messageChannel!.MessageReceived += OnMessageChannelReceived;
        }

        if (!_options.InlineDispatch || _messageChannel != null)
        {
            _ = Task.Run(DispatchLoopAsync);
        }

        // The message-channel path ignores InlineDispatch and always runs the queue dispatch
        // loop: receive callbacks fire on transport threads (e.g. the RUDP polling thread
        // shared by all sessions), so running the handler inline would let one slow handler
        // stall other sessions' receives, accepts, and limit enforcement.
    }

    /// <summary>Enqueues a message for sending. When the queue is full, awaits asynchronously until space frees up (backpressure).</summary>
    public Task SendAsync(object message, SendOptions? options = null) => EnqueueAsync(message, options, null);

    /// <summary>Enqueues the message and waits until it has been written to the wire.</summary>
    public Task SendAndFlushAsync(object message, SendOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            // Already canceled — return canceled immediately, without enqueueing.
            return Task.FromCanceled(cancellationToken);
        }

        return SendAndFlushCoreAsync(message, options, cancellationToken);
    }

    private async Task SendAndFlushCoreAsync(object message, SendOptions? options, CancellationToken cancellationToken)
    {
        TaskCompletionSource<bool> flush = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await EnqueueAsync(message, options, flush).ConfigureAwait(false);

        if (cancellationToken.CanBeCanceled)
        {
            using CancellationTokenRegistration registration = cancellationToken.Register(() => flush.TrySetCanceled(cancellationToken));
            await flush.Task.ConfigureAwait(false);
        }
        else
        {
            await flush.Task.ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Volatile.Write(ref _stopped, 1);

        if (_messageChannel != null)
        {
            _messageChannel.MessageReceived -= OnMessageChannelReceived;
        }

        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        // Teardown never waits for the dispatch worker: on message-oriented transports (RUDP) the
        // disconnect runs on the polling thread shared by every session, so a slow drained handler
        // would stall the whole host (R39). The worker finishes its drain on its own thread — a
        // handler may therefore still be running when Disconnected is raised; keep handlers
        // short and re-entrant (documented in the Shared skill).

        _sendGate.Dispose();
        _dispatchGate.Dispose();

        // Fault the flush waits of items that never reached the wire.
        while (_sendQueue.TryDequeue(out PendingSend leftover))
        {
            leftover.Flush?.TrySetException(new InvalidOperationException("The pipeline has stopped; the message was not sent."));
            FinishSendItem(leftover);
        }

        // Loops catch ObjectDisposedException and exit quietly.
        _streams?.Dispose();
        _wireGate?.Dispose();
        _sendSlots.Dispose();
        _receiveSlots.Dispose();
        _frameReader?.Dispose();
        _cts.Dispose();
    }

    private async Task EnqueueAsync(object message, SendOptions? options, TaskCompletionSource<bool>? flush)
    {
        if (message is null) throw new ArgumentNullException(nameof(message));
        if (_stopped != 0) throw new InvalidOperationException("Cannot send: the pipeline has stopped.");

        // Validated against the queue's level count instead of clamped: a caller that asks for a level the
        // pipeline does not have is misconfigured, not something to silently reorder.
        int priority = options?.Priority ?? 0;
        if ((uint)priority >= (uint)_priorityLevels)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                priority,
                $"Send priority {priority} is outside 0..{_priorityLevels - 1} — raise MessageQueueOptions.PriorityLevels to use it.");
        }

        PendingSend pending;
        if (_budgetMode)
        {
            if (!TryPrepareBudgetedSend(message, options, flush, out pending))
            {
                return; // the message was isolated — the session stays connected
            }
        }
        else
        {
            pending = new PendingSend(message, options, flush, null, 0, null);
        }

        try
        {
            await _sendSlots.WaitAsync(_cts.Token).ConfigureAwait(false); // backpressure: wait for a free slot
        }
        catch (OperationCanceledException)
        {
            ReleaseBudget(pending);
            throw new InvalidOperationException("Cannot send: the pipeline has stopped.");
        }
        catch (ObjectDisposedException)
        {
            ReleaseBudget(pending);
            throw new InvalidOperationException("Cannot send: the pipeline has stopped.");
        }

        if (_stopped != 0)
        {
            ReleaseBudget(pending);
            try
            {
                _sendSlots.Release();
            }
            catch (ObjectDisposedException)
            {
                // Release raced with shutdown — safe to ignore.
            }

            throw new InvalidOperationException("Cannot send: the pipeline has stopped.");
        }

        _sendQueue.Enqueue(pending, priority);
        Interlocked.Increment(ref _pendingSendMessages);
        CommunicationMetrics.RecordQueueMessages(1, CommunicationMetrics.SendDirection, Transport, SessionId);
        _sendGate.Signal();

        // Dispose race: if the pipeline stopped just before this enqueue, the Dispose drain
        // may have missed this item. Both paths use TrySet*, so the first to fire wins and a
        // duplicate is a no-op. Volatile.Read pairs with the stopper's Volatile.Write so this
        // check cannot act on a stale value and strand the flush forever.
        if (Volatile.Read(ref _stopped) != 0)
        {
            flush?.TrySetException(new InvalidOperationException("The pipeline has stopped; the message was not sent."));
        }
    }

    private async Task SendLoopByteAsync()
    {
        using PooledBufferWriter writer = new();
        try
        {
            while (true)
            {
                await _sendGate.WaitAsync(_cts.Token).ConfigureAwait(false);
                if (!_sendQueue.IsEmpty)
                {
                    await WriteCoalescedBatchAsync(writer).ConfigureAwait(false);
                }

                _sendGate.ResetPendingAndResignalIf(() => !_sendQueue.IsEmpty);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception e)
        {
            RequestDisconnect(DisconnectReason.Error, e);
        }
        finally
        {
            DrainSendQueueFaulted();
        }
    }

    private async Task WriteCoalescedBatchAsync(PooledBufferWriter writer)
    {
        writer.Clear();
        _batch.Clear();

        // Hold the wire gate across the whole batch: a stream frame written by OpenStreamAsync's handle
        // must never land inside the batch. With streaming off there is no gate and no extra cost.
        SemaphoreSlim? wireGate = _wireGate;
        if (wireGate is not null)
        {
            await wireGate.WaitAsync(_cts.Token).ConfigureAwait(false);
        }

        try
        {
            await WriteBatchFramesAsync(writer).ConfigureAwait(false);
        }
        finally
        {
            wireGate?.Release();
        }
    }

    private async Task WriteBatchFramesAsync(PooledBufferWriter writer)
    {
        while (_sendQueue.TryDequeue(out PendingSend item))
        {
            int frameStart = writer.WrittenCount;
            try
            {
                writer.GetSpan(LengthPrefixFramer.HeaderSize);
                writer.Advance(LengthPrefixFramer.HeaderSize);

                int payloadLength;
                bool compressed = false;
                if (_compressionEnabled)
                {
                    payloadLength = AppendCompressiblePayload(writer, item, out compressed);
                }
                else if (item.Payload is { } prepared)
                {
                    // Budget mode — serialized at enqueue time (the byte cost must be known before the
                    // message can enter the queue), so only a copy is left here.
                    prepared.AsSpan(0, item.PayloadBytes).CopyTo(writer.GetSpan(item.PayloadBytes));
                    writer.Advance(item.PayloadBytes);
                    payloadLength = item.PayloadBytes;
                }
                else
                {
                    _converter.Serialize(item.Message, writer);
                    payloadLength = writer.WrittenCount - frameStart - LengthPrefixFramer.HeaderSize;
                }

                ValidatePayloadLength(payloadLength);
                BinaryPrimitives.WriteInt32LittleEndian(
                    writer.GetWritableSpan().Slice(frameStart),
                    compressed ? payloadLength | LengthPrefixFramer.CompressedFlag : payloadLength);
            }
            catch (Exception e)
            {
                // Serialization/validation failure — rewind the partial frame and isolate only
                // this item; keep sending the rest.
                writer.RewindTo(frameStart);
                IsolateFailedSend(item, e);
                RetireSendItem(item);
                continue;
            }

            _batch.Add(item);
            if (writer.WrittenCount >= _options.CoalesceLimitBytes)
            {
                break;
            }
        }

        if (_batch.Count == 0)
        {
            return; // everything was isolated — no bytes to send
        }

        bool timing = CommunicationMetrics.SendTimingEnabled;
        long startedTimestamp = timing ? Stopwatch.GetTimestamp() : 0;
        try
        {
            await _byteChannel!.WriteAsync(writer.WrittenMemory, _cts.Token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            foreach (PendingSend pending in _batch)
            {
                pending.Flush?.TrySetException(e);
                RetireSendItem(pending); // left the queue, never reached the wire
            }

            throw;
        }

        if (timing)
        {
            CommunicationMetrics.RecordSendDuration(CommunicationMetrics.ElapsedMilliseconds(startedTimestamp), Transport, SessionId);
        }

        // Account the batch before completing flushes: a caller resumed by SendAndFlushAsync must
        // already observe its messages in SentCount.
        Interlocked.Add(ref _sentCount, _batch.Count);
        CommunicationMetrics.RecordSent(_batch.Count, writer.WrittenCount - (_batch.Count * LengthPrefixFramer.HeaderSize), Transport, SessionId);

        // Complete flushes before releasing slots — caller completion is guaranteed even if
        // Dispose disposes _sendSlots in between.
        foreach (PendingSend pending in _batch)
        {
            CompleteFlush(pending);
            FinishSendItem(pending);
        }

        _sendSlots.Release(_batch.Count); // one release per item
    }

    private async Task SendLoopMessageAsync()
    {
        using PooledBufferWriter writer = new();
        try
        {
            while (true)
            {
                await _sendGate.WaitAsync(_cts.Token).ConfigureAwait(false);

                while (_sendQueue.TryDequeue(out PendingSend item))
                {
                    // The item has left the queue: every exit from here on — success, isolation,
                    // serialization failure, transport failure, cancellation — must return its
                    // queue accounting and slot exactly once (F03.4 leak).
                    try
                    {
                        writer.Clear();

                        ReadOnlyMemory<byte> payload;
                        try
                        {
                            if (item.Payload is { } prepared)
                            {
                                // Budget mode — serialized at enqueue time.
                                payload = new ReadOnlyMemory<byte>(prepared, 0, item.PayloadBytes);
                            }
                            else
                            {
                                _converter.Serialize(item.Message, writer);

                                // Empty payload / over limit — enforce the same contract as the receiver
                                // (reject before deserialization) at send time, so this item is isolated
                                // locally instead of the peer dropping the connection (same validation
                                // as the byte path).
                                ValidatePayloadLength(writer.WrittenCount);
                                payload = writer.WrittenMemory;
                            }
                        }
                        catch (Exception e)
                        {
                            // Serialization/validation failure — isolate this item and keep sending.
                            IsolateFailedSend(item, e);
                            continue;
                        }

                        bool timing = CommunicationMetrics.SendTimingEnabled;
                        long startedTimestamp = timing ? Stopwatch.GetTimestamp() : 0;
                        try
                        {
                            await _messageChannel!.SendAsync(payload, item.Options, _cts.Token).ConfigureAwait(false);
                            if (timing)
                            {
                                CommunicationMetrics.RecordSendDuration(CommunicationMetrics.ElapsedMilliseconds(startedTimestamp), Transport, SessionId);
                            }

                            // Account before completing the flush: a caller resumed by SendAndFlushAsync must
                            // already observe this message in SentCount.
                            Interlocked.Increment(ref _sentCount);
                            CommunicationMetrics.RecordSent(1, payload.Length, Transport, SessionId);
                            CompleteFlush(item); // flush last — completion still survives a lost slot release in the Dispose race (finally)
                        }
                        catch (SendRejectedException e)
                        {
                            // Transport refusal (peer queue saturated) — isolate this message only. A slow
                            // peer must not be able to kill its own session (round-2 regression fix).
                            IsolateFailedSend(item, e);
                        }
                        catch (Exception e)
                        {
                            item.Flush?.TrySetException(e);
                            throw;
                        }
                    }
                    finally
                    {
                        RetireSendItem(item);
                    }
                }

                _sendGate.ResetPendingAndResignalIf(() => !_sendQueue.IsEmpty);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception e)
        {
            RequestDisconnect(DisconnectReason.Error, e);
        }
        finally
        {
            DrainSendQueueFaulted();
        }
    }

    /// <summary>
    /// Completes a caller's flush promise. Every send path accounts the message first — a caller
    /// resumed by <see cref="SendAndFlushAsync"/> must already see it in <see cref="SentCount"/> — and
    /// only then notifies, so completion never exposes a stale count.
    /// </summary>
    private void CompleteFlush(PendingSend item)
    {
        BeforeFlushCompletes?.Invoke();
        item.Flush?.TrySetResult(true);
    }

    private async Task ReceiveLoopByteAsync()
    {
        try
        {
            while (true)
            {
                ReadOnlyMemory<byte> frame = await _frameReader!.ReadFrameAsync(_cts.Token).ConfigureAwait(false);
                if (frame.IsEmpty)
                {
                    RequestDisconnect(DisconnectReason.Remote, null);
                    return;
                }

                object message;
                bool compressed = _frameReader.LastFrameCompressed;

                if (_frameReader.LastFrameIsStream)
                {
                    // Streaming (COM-F08): the bytes belong to the stream channel, never to the message
                    // converter. The reader's slice dies at the next read, so the multiplexer copies before
                    // returning.
                    if (_streams is null)
                    {
                        // A stream frame from a peer that never negotiated streaming: fail closed rather
                        // than hand its bytes to the converter, which would misread them.
                        RecordDroppedMessage("stream_unexpected");
                        RequestDisconnect(DisconnectReason.Error,
                            new InvalidDataException("Received a stream frame while streaming is disabled."));
                        return;
                    }

                    try
                    {
                        _streams.OnFrame(frame);
                    }
                    catch (InvalidDataException e)
                    {
                        // Fail closed: a malformed stream frame is never partially applied.
                        RecordDroppedMessage("stream_protocol");
                        RequestDisconnect(DisconnectReason.Error, e);
                        return;
                    }

                    Interlocked.Increment(ref _receivedCount);
                    CommunicationMetrics.RecordReceived(frame.Length, Transport, SessionId);
                    continue;
                }

                // Inbound rate limit (COM-F09): checked after the stream branch — a stream's window already
                // bounds its frames — and before decompression/deserialization, so a flood never reaches the
                // converter. Dropping here leaves framing intact: the whole frame was already read.
                int decompressionLimit = _maxDecompressedFrameBytes;
                if (_receiveLimiter is { } limiter)
                {
                    ReceiveLimitResult verdict = limiter.TryAcquire(frame.Length);
                    if (verdict != ReceiveLimitResult.Allowed)
                    {
                        RecordRateLimited(verdict);
                        if (limiter.Policy == ReceiveLimitPolicy.Disconnect)
                        {
                            RequestDisconnect(DisconnectReason.RateLimit,
                                new InvalidOperationException("The inbound message rate limit was exceeded."));
                            return;
                        }

                        continue;
                    }

                    if (compressed)
                    {
                        // Wire bytes are not the cost of a compressed frame — decompression CPU grows with
                        // the output, and it runs before anything can be billed. Bound the work at what the
                        // byte budget can still pay for (the wire bytes just spent included), then bill the
                        // output size below; otherwise a stream of 100-byte frames could each spend a full
                        // MaxDecompressedFrameBytes of CPU for 100 tokens (COM-SEC-002).
                        decompressionLimit = (int)Math.Min(
                            (long)decompressionLimit,
                            (long)frame.Length + limiter.AvailableBytes);
                    }
                }

                try
                {
                    if (!compressed)
                    {
                        message = _converter.Deserialize(frame.Span);
                    }
                    else if (!_compressionEnabled)
                    {
                        // A flagged frame from a peer that never negotiated compression is a protocol
                        // error: forwarding its bytes to the converter would misread them.
                        RecordDroppedMessage("compression_unexpected");
                        RequestDisconnect(DisconnectReason.Error,
                            new InvalidDataException("Received a compressed frame while payload compression is disabled."));
                        return;
                    }
                    else if (!TryDecompress(frame, decompressionLimit, out message, out int decompressedLength,
                        out bool overLimit, out Exception? decompressionError))
                    {
                        if (overLimit && decompressionLimit < _maxDecompressedFrameBytes)
                        {
                            // The budget, not the configured ceiling, ended the frame: the work was bounded,
                            // so it is a rate-limit drop, never a bomb (and no CPU was wasted on the rest).
                            RecordRateLimited(ReceiveLimitResult.ByteLimit);
                            if (_receiveLimiter!.Policy == ReceiveLimitPolicy.Disconnect)
                            {
                                RequestDisconnect(DisconnectReason.RateLimit,
                                    new InvalidOperationException("The inbound message rate limit was exceeded."));
                                return;
                            }

                            continue;
                        }

                        // Fail closed: an over-limit or malformed frame is never partially processed.
                        RecordDroppedMessage(overLimit ? "decompression_bomb" : "decompression_error");
                        RequestDisconnect(DisconnectReason.Error, decompressionError);
                        return;
                    }
                    else
                    {
                        // Bill the expanded bytes: the frame's rate-limit cost is its decompressed size.
                        if (_receiveLimiter is { } chargeLimiter &&
                            !chargeLimiter.TryChargeAdditionalBytes(decompressedLength - frame.Length))
                        {
                            RecordRateLimited(ReceiveLimitResult.ByteLimit);
                            if (chargeLimiter.Policy == ReceiveLimitPolicy.Disconnect)
                            {
                                RequestDisconnect(DisconnectReason.RateLimit,
                                    new InvalidOperationException("The inbound message rate limit was exceeded."));
                                return;
                            }

                            continue;
                        }

                        Interlocked.Increment(ref _decompressedReceiveCount);
                        CommunicationMetrics.RecordDecompressed(Transport, SessionId);
                    }
                }
                catch (Exception e)
                {
                    // Same accounting and trace as the message-channel conversion (TryDeserializeReceived).
                    RecordDroppedMessage("deserialize");
                    Trace.TraceError($"Deserialization failed — message dropped: {e}");
                    RequestDisconnect(DisconnectReason.Error, e);
                    return;
                }

                Interlocked.Increment(ref _receivedCount);
                CommunicationMetrics.RecordReceived(frame.Length, Transport, SessionId);
                await DispatchReceivedAsync(message).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidDataException e)
        {
            // The reader rejects two different things: a bad length (zero/negative or over MaxFrameLength),
            // and a header claiming the frame is both compressed and a stream frame. Only the first is a
            // size problem — counting the second as frame_too_large sent operators after a limit that was
            // never reached. The flags are reported by the header that threw, so they tell the two apart.
            RecordDroppedMessage(_frameReader!.LastFrameIsStream && _frameReader.LastFrameCompressed
                ? "stream_protocol"
                : "frame_too_large");
            RequestDisconnect(DisconnectReason.Error, e);
        }
        catch (TimeoutException e)
        {
            // Frame completion deadline exceeded — slowloris defense. Drops only this
            // session; the process survives.
            RequestDisconnect(DisconnectReason.Timeout, e);
        }
        catch (Exception e)
        {
            RequestDisconnect(DisconnectReason.Error, e);
        }
    }

    /// <summary>
    /// Appends one frame payload, compressing it when it reaches the threshold and actually shrinks.
    /// </summary>
    /// <returns>The payload length written after the header.</returns>
    private int AppendCompressiblePayload(PooledBufferWriter writer, PendingSend item, out bool compressed)
    {
        ReadOnlyMemory<byte> raw;
        if (item.Payload is { } prepared)
        {
            raw = prepared.AsMemory(0, item.PayloadBytes);
        }
        else
        {
            // The threshold decision needs the size before anything reaches the frame, so stage once.
            _sendScratch.Clear();
            _converter.Serialize(item.Message, _sendScratch);
            raw = _sendScratch.WrittenMemory;
        }

        ValidatePayloadLength(raw.Length);
        compressed = false;
        if (raw.Length >= _compressionThreshold && TryCompress(raw, out int compressedLength) && compressedLength < raw.Length)
        {
            _compressedScratch.WrittenSpan.CopyTo(writer.GetSpan(compressedLength));
            writer.Advance(compressedLength);
            compressed = true;
            Interlocked.Increment(ref _compressedSendCount);
            CommunicationMetrics.RecordCompressed(raw.Length, compressedLength, Transport, SessionId);
            return compressedLength;
        }

        raw.Span.CopyTo(writer.GetSpan(raw.Length));
        writer.Advance(raw.Length);
        return raw.Length;
    }

    /// <summary>Compresses <paramref name="raw"/> into <see cref="_compressedScratch"/>; a failure falls back to void.</summary>
    private bool TryCompress(ReadOnlyMemory<byte> raw, out int length)
    {
        length = 0;
        _compressedScratch.Clear();
        try
        {
            // Brotli at Fastest: the BCL codec that exists on netstandard2.1 (ZLibStream arrived in
            // .NET 6) and, at this level, cheap enough that a 512-byte payload still pays off.
            using (BrotliStream brotli = new(_compressedSink, CompressionLevel.Fastest, leaveOpen: true))
            {
                brotli.Write(raw.Span);
            }

            length = _compressedScratch.WrittenCount;
            return length > 0;
        }
        catch (Exception e)
        {
            // Compression must never fail a send — the raw payload still goes out.
            Trace.TraceError($"Payload compression failed — sending uncompressed: {e}");
            return false;
        }
    }

    /// <summary>
    /// Decompresses one frame into a pooled buffer bounded by <paramref name="limit"/> (and therefore
    /// by <see cref="MessageQueueOptions.MaxDecompressedFrameBytes"/>).
    /// </summary>
    private bool TryDecompress(
        ReadOnlyMemory<byte> frame,
        int limit,
        out object message,
        out int decompressedLength,
        out bool overLimit,
        out Exception? error)
    {
        message = null!;
        decompressedLength = 0;
        overLimit = false;
        error = null;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Min(Math.Max(frame.Length * 2, 1024), limit));
        int written = 0;
        try
        {
            ReadOnlyMemoryStream source = new(frame);
            using BrotliStream brotli = new(source, CompressionMode.Decompress, leaveOpen: false);
            while (true)
            {
                // ArrayPool buckets round up (Rent(1000).Length == 1024), so the usable window is the
                // configured limit, never the rented array length — otherwise an expansion of 1001..1024
                // bytes would slip past a limit of 1000 without ever hitting the check below.
                int capacity = Math.Min(buffer.Length, limit);
                if (written == capacity)
                {
                    if (written >= limit)
                    {
                        // Probe instead of assuming: a frame that expands to exactly the limit is
                        // legitimate, anything beyond it is a bomb.
                        Span<byte> probe = stackalloc byte[1];
                        if (brotli.Read(probe) > 0)
                        {
                            overLimit = true;
                            error = new InvalidDataException(
                                $"A compressed frame expands beyond the limit of {limit} bytes.");
                            return false;
                        }

                        break;
                    }

                    int grown = (int)Math.Min((long)buffer.Length * 2, limit);
                    byte[] bigger = ArrayPool<byte>.Shared.Rent(grown);
                    Array.Copy(buffer, bigger, written);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = bigger;
                    continue; // re-measure the new bucket against the limit
                }

                int read = brotli.Read(buffer.AsSpan(written, capacity - written));
                if (read <= 0)
                {
                    break;
                }

                written += read;
            }

            // The converter contract is span-in, no retention — the array goes back to the pool below.
            message = _converter.Deserialize(new ReadOnlySpan<byte>(buffer, 0, written));
            decompressedLength = written;
            return true;
        }
        catch (Exception e)
        {
            error = e;
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void OnMessageChannelReceived(ReadOnlyMemory<byte> payload)
    {
        if (_stopped != 0)
        {
            return;
        }

        // Enforce the frame limit before copying: LiteNetLib's reassembly has no practical cap of
        // its own (MaxFragmentsCount ≈ 90MB), so the default limit must be enforced here for the
        // receive-amplification defense to hold on RUDP.
        if (payload.Length > _options.MaxFrameLength)
        {
            RecordDroppedMessage("frame_too_large");
            RequestDisconnect(DisconnectReason.Error,
                new InvalidDataException(
                    $"Message length {payload.Length} exceeds the limit of {_options.MaxFrameLength}."));
            return;
        }

        // Rate limit before copying: the pooled buffer is the scarce resource a flood would consume.
        if (_receiveLimiter is { } limiter)
        {
            ReceiveLimitResult verdict = limiter.TryAcquire(payload.Length);
            if (verdict != ReceiveLimitResult.Allowed)
            {
                RecordRateLimited(verdict);
                if (limiter.Policy == ReceiveLimitPolicy.Disconnect)
                {
                    RequestDisconnect(DisconnectReason.RateLimit,
                        new InvalidOperationException("The inbound message rate limit was exceeded."));
                }

                return;
            }
        }

        // The payload is valid only inside this callback, and deserializing it here would run the
        // converter on the transport thread — copy into a pooled buffer and deserialize on the
        // dispatch worker instead.
        byte[] rented = ArrayPool<byte>.Shared.Rent(payload.Length);
        payload.Span.CopyTo(rented);
        _ = EnqueueRawForDispatchAsync(rented, payload.Length);
    }

    private ValueTask DispatchReceivedAsync(object message)
    {
        if (_options.InlineDispatch)
        {
            DispatchInline(message);
            return default;
        }

        return EnqueueForDispatchAsync(message);
    }

    private void DispatchInline(object message)
    {
        try
        {
            _handler.HandleMessage(message);
        }
        catch (Exception e)
        {
            Trace.TraceError($"Handler exception — isolated, continuing: {e}");
        }
    }

    private async ValueTask EnqueueForDispatchAsync(object message)
    {
        // Count messages held while waiting for a slot so accumulation stays bounded: if the
        // handler falls behind, the UDP path cannot slow the peer down, so fail closed and
        // disconnect (flow control). On byte-stream channels (TCP/IPC) this method is awaited
        // inline by the receive loop, so concurrent waits never exceed 1 there and the peer is
        // slowed by simply not reading — the message and byte ceilings bound the message-oriented
        // (RUDP) path, which has no transport backpressure.
        int waiting = Interlocked.Increment(ref _pendingReceives);
        if (waiting > _options.MaxPendingMessages)
        {
            Interlocked.Decrement(ref _pendingReceives);
            RecordDroppedMessage("flow_control");
            RequestDisconnect(DisconnectReason.FlowControl,
                new InvalidOperationException(
                    $"{waiting} unprocessed received messages exceed the limit of {_options.MaxPendingMessages}; disconnecting (flow control)."));
            return;
        }

        try
        {
            await _receiveSlots.WaitAsync(_cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        finally
        {
            Interlocked.Decrement(ref _pendingReceives);
        }

        _receiveQueue.Enqueue(message);
        _dispatchGate.Signal();
        CommunicationMetrics.RecordQueueMessages(1, CommunicationMetrics.ReceiveDirection, Transport, SessionId);
    }

    /// <summary>
    /// Copies a transport-owned payload and queues it for deserialization **on the dispatch worker**.
    /// The transport callback (for RUDP the host's single polling thread) must not run a converter:
    /// a slow converter there would delay every session sharing that thread.
    /// </summary>
    private ValueTask EnqueueRawForDispatchAsync(byte[] buffer, int length)
    {
        long queuedBytes = Interlocked.Add(ref _pendingReceiveBytes, length);
        if (queuedBytes > _options.MaxPendingReceiveBytes)
        {
            Interlocked.Add(ref _pendingReceiveBytes, -length);
            ArrayPool<byte>.Shared.Return(buffer);
            RecordDroppedMessage("flow_control");
            RequestDisconnect(DisconnectReason.FlowControl,
                new InvalidOperationException(
                    $"{queuedBytes} unprocessed received bytes exceed the limit of {_options.MaxPendingReceiveBytes}; disconnecting (flow control)."));
            return default;
        }

        int waiting = Interlocked.Increment(ref _pendingReceives);
        if (waiting > _options.MaxPendingMessages)
        {
            Interlocked.Decrement(ref _pendingReceives);
            Interlocked.Add(ref _pendingReceiveBytes, -length);
            ArrayPool<byte>.Shared.Return(buffer);
            RecordDroppedMessage("flow_control");
            RequestDisconnect(DisconnectReason.FlowControl,
                new InvalidOperationException(
                    $"{waiting} unprocessed received messages exceed the limit of {_options.MaxPendingMessages}; disconnecting (flow control)."));
            return default;
        }

        try
        {
            // The transport callback must not block (the RUDP polling thread is shared), so a full
            // dispatch queue fails closed instead of waiting for a slot.
            bool slotTaken;
            try
            {
                slotTaken = _receiveSlots.Wait(0);
            }
            catch (ObjectDisposedException)
            {
                slotTaken = false; // Dispose raced — treat as a full queue and release the rental
            }

            if (!slotTaken)
            {
                Interlocked.Add(ref _pendingReceiveBytes, -length);
                ArrayPool<byte>.Shared.Return(buffer);
                RecordDroppedMessage("flow_control");
                RequestDisconnect(DisconnectReason.FlowControl,
                    new InvalidOperationException(
                        "The receive dispatch queue is full; disconnecting (flow control)."));
                return default;
            }

            _receiveQueue.Enqueue(new RawReceive(buffer, length));
            _dispatchGate.Signal();
            CommunicationMetrics.RecordQueueMessages(1, CommunicationMetrics.ReceiveDirection, Transport, SessionId);
            CommunicationMetrics.RecordQueueBytes(length, CommunicationMetrics.ReceiveDirection, Transport, SessionId);
            return default;
        }
        finally
        {
            Interlocked.Decrement(ref _pendingReceives);
        }
    }

    /// <summary>
    /// Converts one queued item into a message and always returns a pooled rental. Shared by the
    /// dispatch loop and the shutdown drain — a divergence between those two paths was the round-2
    /// leak/message-loss regression, so the conversion lives in exactly one place.
    /// </summary>
    private bool TryDeserializeReceived(object item, bool reportFailure, out object? message)
    {
        message = item;
        if (item is not RawReceive raw)
        {
            return true;
        }

        message = null;
        try
        {
            message = _converter.Deserialize(raw.Buffer.AsSpan(0, raw.Length));
            Interlocked.Increment(ref _receivedCount);
            CommunicationMetrics.RecordReceived(raw.Length, Transport, SessionId);
            return true;
        }
        catch (Exception e)
        {
            RecordDroppedMessage("deserialize");
            Trace.TraceError($"Deserialization failed — message dropped: {e}");
            if (reportFailure)
            {
                RequestDisconnect(DisconnectReason.Error, e);
            }

            return false;
        }
        finally
        {
            Interlocked.Add(ref _pendingReceiveBytes, -raw.Length);
            CommunicationMetrics.RecordQueueBytes(-raw.Length, CommunicationMetrics.ReceiveDirection, Transport, SessionId);
            ArrayPool<byte>.Shared.Return(raw.Buffer);
        }
    }

    private async Task DispatchLoopAsync()
    {
        try
        {
            while (true)
            {
                await _dispatchGate.WaitAsync(_cts.Token).ConfigureAwait(false);

                int count = 0;
                while (_receiveQueue.TryDequeue(out object? item))
                {
                    count++;
                    CommunicationMetrics.RecordQueueMessages(-1, CommunicationMetrics.ReceiveDirection, Transport, SessionId);
                    if (TryDeserializeReceived(item, reportFailure: true, out object? message) && message is not null)
                    {
                        DispatchInline(message);
                    }
                }

                if (count > 0)
                {
                    _receiveSlots.Release(count); // one release per drain
                }

                _dispatchGate.ResetPendingAndResignalIf(() => !_receiveQueue.IsEmpty);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            // Messages that arrived just before the disconnect/stop are still delivered
            // before the loop exits.
            int leftover = 0;
            while (_receiveQueue.TryDequeue(out object? item))
            {
                leftover++;
                CommunicationMetrics.RecordQueueMessages(-1, CommunicationMetrics.ReceiveDirection, Transport, SessionId);
                // Same conversion as the dispatch loop, but teardown failures are not re-reported.
                if (TryDeserializeReceived(item, reportFailure: false, out object? message) && message is not null)
                {
                    DispatchInline(message);
                }
            }

            if (leftover > 0)
            {
                try
                {
                    _receiveSlots.Release(leftover);
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    private void RequestDisconnect(DisconnectReason reason, Exception? exception)
    {
        if (Volatile.Read(ref _stopped) != 0)
        {
            return; // errors raised during teardown are not reported
        }

        if (Interlocked.Exchange(ref _notifiedDisconnect, 1) != 0)
        {
            return;
        }

        try
        {
            NotifyDisconnected(reason, exception);
        }
        finally
        {
            // Teardown must run whatever the subscribers do: a throwing handler would otherwise leave
            // the pipeline "connected" forever — sends keep queuing into a dead channel (COM-ARCH-014).

            // Fail pending stream operations now rather than when the owner gets around to disposing — a
            // blocked reader must not wait for an application teardown that may take a while.
            _streams?.FailAll();

            // Stop after notifying — even a standalone pipeline then faults later sends and its
            // loops exit. Order matters: stopping first could re-enter this path from subscribers
            // or let teardown suppress the notification.
            Volatile.Write(ref _stopped, 1);
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>Raises <see cref="Disconnected"/>, isolating throwing subscribers so one cannot block the teardown that follows.</summary>
    private void NotifyDisconnected(DisconnectReason reason, Exception? exception)
    {
        Action<DisconnectReason, Exception?>? subscribers = Disconnected;
        if (subscribers is null)
        {
            return;
        }

        foreach (Delegate subscriber in subscribers.GetInvocationList())
        {
            try
            {
                ((Action<DisconnectReason, Exception?>)subscriber)(reason, exception);
            }
            catch (Exception e)
            {
                Trace.TraceError($"Disconnected subscriber exception — isolated, continuing: {e}");
            }
        }
    }

    private void ReleaseSlotQuietly()
    {
        try
        {
            _sendSlots.Release();
        }
        catch (ObjectDisposedException)
        {
            // Release raced with shutdown — safe to ignore.
        }
    }

    /// <summary>
    /// Validates the send payload length (shared by both send paths): empty payloads are
    /// rejected because the peer cannot tell them apart from EOF, and an over-limit payload
    /// is better isolated locally before sending than rejected by the receiver (which would
    /// drop the connection).
    /// </summary>
    /// <exception cref="ArgumentException">The length is zero/negative or exceeds <see cref="MessageQueueOptions.MaxFrameLength"/>.</exception>
    private void ValidatePayloadLength(int payloadLength)
    {
        if (payloadLength <= 0 || payloadLength > _options.MaxFrameLength)
        {
            throw new ArgumentException(
                $"Serialized payload length {payloadLength} must be greater than 0 and at most {_options.MaxFrameLength}.");
        }
    }

    /// <summary>Isolates a single send item: faults its flush and reports it as failed. The send loop continues; the item's queue accounting and slot are returned by the caller's <see cref="RetireSendItem"/>.</summary>
    private void IsolateFailedSend(PendingSend item, Exception e)
    {
        item.Flush?.TrySetException(e);
        ReportIsolatedSend(e);
    }

    /// <summary>Counts and reports one isolated send — the session stays connected; only that message is lost.</summary>
    private void ReportIsolatedSend(Exception e)
    {
        Interlocked.Increment(ref _sendFailedCount);
        CommunicationMetrics.RecordSendFailed(Transport, SessionId);
        string reason = e is SendRejectedException ? "Send refused by the transport (message isolated, session kept)" : "Serialization failed (item isolated)";
        Trace.TraceError($"{reason}: {e}");
        RaiseSendFailed(e);
    }

    /// <summary>
    /// Budget mode: serializes before enqueueing (the byte cost must be known before the message can enter
    /// the queue), reserves <see cref="MessageQueueOptions.MaxPendingBytes"/> and the message's category
    /// budget, and isolates the message when a reservation would exceed either ceiling.
    /// </summary>
    /// <returns><c>false</c> when the message was isolated instead of queued.</returns>
    private bool TryPrepareBudgetedSend(object message, SendOptions? options, TaskCompletionSource<bool>? flush, out PendingSend pending)
    {
        pending = default;
        byte[] payload;
        int length;
        try
        {
            using PooledBufferWriter writer = new();
            _converter.Serialize(message, writer);
            length = writer.WrittenCount;
            ValidatePayloadLength(length);
            payload = ArrayPool<byte>.Shared.Rent(length);
            writer.WrittenSpan.CopyTo(payload);
        }
        catch (Exception e)
        {
            // Same isolation contract as the send loop: one unserializable message never kills the session.
            flush?.TrySetException(e);
            ReportIsolatedSend(e);
            return false;
        }

        long? totalBudget = _options.MaxPendingBytes;
        long reserved = totalBudget is null ? 0 : Interlocked.Add(ref _pendingSendBytes, length);
        if (totalBudget is { } budget && reserved > budget)
        {
            Interlocked.Add(ref _pendingSendBytes, -length);
            ArrayPool<byte>.Shared.Return(payload);
            SendRejectedException rejection = new(
                $"Refusing to queue {length} bytes: {reserved} pending bytes would exceed the send budget of {budget}.");
            flush?.TrySetException(rejection);
            ReportIsolatedSend(rejection);
            CommunicationMetrics.RecordDropped("budget", Transport, SessionId);
            return false;
        }

        CategoryBudget? category = null;
        if (_categoryBudgets is not null && options?.Category is { Length: > 0 } name && _categoryBudgets.TryGetValue(name, out CategoryBudget? configured))
        {
            long categoryReserved = Interlocked.Add(ref configured.Pending, length);
            if (categoryReserved > configured.Limit)
            {
                Interlocked.Add(ref configured.Pending, -length);
                if (totalBudget is not null)
                {
                    Interlocked.Add(ref _pendingSendBytes, -length);
                }

                ArrayPool<byte>.Shared.Return(payload);
                SendRejectedException rejection = new(
                    $"Refusing to queue {length} bytes: {categoryReserved} pending bytes in category '{name}' would exceed its budget of {configured.Limit}.");
                flush?.TrySetException(rejection);
                ReportIsolatedSend(rejection);
                CommunicationMetrics.RecordDropped("category_budget", Transport, SessionId);
                return false;
            }

            category = configured;
        }

        if (totalBudget is not null)
        {
            CommunicationMetrics.RecordQueueBytes(length, CommunicationMetrics.SendDirection, Transport, SessionId);
        }

        pending = new PendingSend(message, options, flush, payload, length, category);
        return true;
    }

    /// <summary>Returns the reservations of a send that never entered the queue.</summary>
    private void ReleaseBudget(PendingSend item)
    {
        if (item.Payload is not { } payload)
        {
            return;
        }

        if (_options.MaxPendingBytes is not null)
        {
            Interlocked.Add(ref _pendingSendBytes, -item.PayloadBytes);
            CommunicationMetrics.RecordQueueBytes(-item.PayloadBytes, CommunicationMetrics.SendDirection, Transport, SessionId);
        }

        if (item.Category is { } category)
        {
            Interlocked.Add(ref category.Pending, -item.PayloadBytes);
        }

        ArrayPool<byte>.Shared.Return(payload);
    }

    /// <summary>
    /// Returns a send item's queue accounting and slot exactly once. Called from a <c>finally</c> for
    /// every item that has left the send queue — the single retirement point shared by success,
    /// isolation, serialization failure, transport failure, and cancellation (F03.4 leak).
    /// </summary>
    private void RetireSendItem(PendingSend item)
    {
        FinishSendItem(item);
        ReleaseSlotQuietly();
    }

    private void FinishSendItem(PendingSend item)
    {
        ReleaseBudget(item);

        Interlocked.Decrement(ref _pendingSendMessages);
        CommunicationMetrics.RecordQueueMessages(-1, CommunicationMetrics.SendDirection, Transport, SessionId);
    }

    /// <summary>Counts one message that never reached the handler, tagged by reason.</summary>
    private void RecordDroppedMessage(string reason)
    {
        Interlocked.Increment(ref _droppedCount);
        CommunicationMetrics.RecordDropped(reason, Transport, SessionId);
    }

    /// <summary>Counts one message refused by the inbound rate limit, tagged with which bucket and the response.</summary>
    private void RecordRateLimited(ReceiveLimitResult verdict)
    {
        string reason = verdict == ReceiveLimitResult.ByteLimit ? "bytes" : "messages";
        string action = _receiveLimiter!.Policy == ReceiveLimitPolicy.Disconnect ? "disconnect" : "drop";
        RecordDroppedMessage("rate_limit");
        CommunicationMetrics.RecordRateLimitRejected(reason, action, Transport, SessionId);
    }

    /// <summary>Notifies <see cref="SendFailed"/> subscribers — a throwing subscriber cannot break the send loop.</summary>
    private void RaiseSendFailed(Exception error)
    {
        EventHandler<SendFailureEventArgs>? subscribers = SendFailed;
        if (subscribers is null)
        {
            return;
        }

        SendFailureEventArgs args = new(error);
        foreach (Delegate subscriber in subscribers.GetInvocationList())
        {
            try
            {
                ((EventHandler<SendFailureEventArgs>)subscriber)(this, args);
            }
            catch (Exception e)
            {
                Trace.TraceError($"SendFailed handler exception — isolated, continuing: {e}");
            }
        }
    }

    private void DrainSendQueueFaulted()
    {
        InvalidOperationException error = new("The pipeline has stopped; the message was not sent.");
        while (_sendQueue.TryDequeue(out PendingSend leftover))
        {
            leftover.Flush?.TrySetException(error);
            FinishSendItem(leftover);
        }
    }

    private readonly struct PendingSend
    {
        public PendingSend(object message, SendOptions? options, TaskCompletionSource<bool>? flush, byte[]? payload, int payloadBytes, CategoryBudget? category)
        {
            Message = message;
            Options = options;
            Flush = flush;
            Payload = payload;
            PayloadBytes = payloadBytes;
            Category = category;
        }

        public object Message { get; }
        public SendOptions? Options { get; }
        public TaskCompletionSource<bool>? Flush { get; }

        /// <summary>Serialized payload rented from the array pool — set only in budget mode.</summary>
        public byte[]? Payload { get; }

        /// <summary>Payload length in <see cref="Payload"/> (the rented array may be longer).</summary>
        public int PayloadBytes { get; }

        /// <summary>Category reservation held by this item — <c>null</c> when no category budget matched.</summary>
        public CategoryBudget? Category { get; }
    }

    /// <summary>One category's configured ceiling and the bytes it currently holds.</summary>
    private sealed class CategoryBudget
    {
        public CategoryBudget(long limit) => Limit = limit;

        public long Limit { get; }

        public long Pending;
    }

    /// <summary>
    /// Send queue with optional priority levels. <c>levels == 1</c> is a single FIFO queue — exactly the
    /// pre-existing behavior, no extra allocation and no ordering change. With more levels the non-empty
    /// levels are served round-robin, highest first and wrapping from level <c>0</c> back to the highest,
    /// with FIFO inside each level. A level keeps its turn for up to <c>burst</c> messages; the turn of the
    /// lowest level is a single message and closes the cycle, so one cycle is <c>burst</c> messages from each
    /// level above the lowest plus one from the lowest. Every level therefore waits behind at most
    /// <c>(levels - 1) * burst</c> messages from the other levels — no level, middle ones included, can be
    /// starved, and the lowest level keeps the historical <c>burst + 1</c> bound at two levels.
    /// <c>burst == 0</c> keeps strict priority instead (the highest non-empty level always wins).
    /// </summary>
    private sealed class SendQueue
    {
        private readonly ConcurrentQueue<PendingSend>[] _levels;
        private readonly int _burst;
        private int _cursor; // level whose turn it is in the rotation (starts at the highest)
        private int _served; // messages served from _cursor's level in this turn

        public SendQueue(int levels, int burst)
        {
            _levels = new ConcurrentQueue<PendingSend>[levels];
            for (int i = 0; i < levels; i++)
            {
                _levels[i] = new ConcurrentQueue<PendingSend>();
            }

            _burst = burst;
            _cursor = levels - 1;
        }

        public bool IsEmpty
        {
            get
            {
                for (int i = 0; i < _levels.Length; i++)
                {
                    if (!_levels[i].IsEmpty)
                    {
                        return false;
                    }
                }

                return true;
            }
        }

        public void Enqueue(PendingSend item, int priority) => _levels[priority].Enqueue(item);

        public bool TryDequeue(out PendingSend item)
        {
            if (_levels.Length == 1)
            {
                return _levels[0].TryDequeue(out item);
            }

            while (true)
            {
                int chosen = -1;
                if (_burst == 0)
                {
                    // Strict priority: the highest non-empty level always wins; lower levels wait by choice.
                    for (int i = _levels.Length - 1; i >= 0; i--)
                    {
                        if (!_levels[i].IsEmpty)
                        {
                            chosen = i;
                            break;
                        }
                    }
                }
                else
                {
                    // Round-robin: walk down from the cursor and wrap from the lowest level to the highest.
                    for (int step = 0; step < _levels.Length; step++)
                    {
                        int i = (_cursor - step + _levels.Length) % _levels.Length;
                        if (!_levels[i].IsEmpty)
                        {
                            chosen = i;
                            break;
                        }
                    }
                }

                if (chosen < 0)
                {
                    item = default;
                    return false;
                }

                if (chosen != _cursor)
                {
                    _cursor = chosen;
                    _served = 0;
                }

                if (_levels[chosen].TryDequeue(out item))
                {
                    if (_burst > 0)
                    {
                        _served++;

                        // The lowest level's single message closes the cycle; a level above it yields after
                        // its burst. Either way the cursor drops one level and wraps 0 -> highest.
                        if (_served >= _burst || chosen == 0)
                        {
                            _cursor = (chosen - 1 + _levels.Length) % _levels.Length;
                            _served = 0;
                        }
                    }

                    return true;
                }

                // Lost a race with a concurrent drain — re-scan. Terminates because a fully empty queue
                // returns above; producers only ever add work.
            }
        }
    }

    private static Dictionary<string, CategoryBudget>? BuildCategoryBudgets(IReadOnlyDictionary<string, long>? configured)
    {
        if (configured is not { Count: > 0 })
        {
            return null;
        }

        Dictionary<string, CategoryBudget> budgets = new(configured.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, long> pair in configured)
        {
            budgets.Add(pair.Key, new CategoryBudget(pair.Value));
        }

        return budgets;
    }

    /// <summary>
    /// A transport-owned payload copied into a pooled buffer, waiting for the dispatch worker to
    /// deserialize it — keep the converter off the transport thread.
    /// </summary>
    private sealed class RawReceive
    {
        public RawReceive(byte[] buffer, int length)
        {
            Buffer = buffer;
            Length = length;
        }

        public byte[] Buffer { get; }

        public int Length { get; }
    }
}
