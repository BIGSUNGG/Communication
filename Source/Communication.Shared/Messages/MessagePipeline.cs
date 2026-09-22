using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Channels;
using Communication.Shared.Connection;
using Communication.Shared.Framing;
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
    private readonly ConcurrentQueue<PendingSend> _sendQueue = new();
    private readonly ConcurrentQueue<object> _receiveQueue = new();
    private readonly SignalGate _sendGate = new();
    private readonly SignalGate _dispatchGate = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly LengthPrefixFrameReader? _frameReader;
    private readonly List<PendingSend> _batch = new();
    private int _started;              // Start-once guard
    private int _stopped;              // 0 = running, 1 = stopped
    private int _disposed;             // Dispose-once guard — cleanup must run even if the disconnect notification set _stopped first
    private int _notifiedDisconnect;   // disconnect event fires at most once
    private int _pendingReceives;      // messages held while waiting for a dispatch slot — bounds accumulation on the message-channel path

    /// <summary>Pipeline over a byte-stream channel (length-prefix framing + coalesced sends).</summary>
    public MessagePipeline(IByteChannel channel, IMessageConverter converter, IMessageHandler handler, MessageQueueOptions? options = null)
    {
        _byteChannel = channel ?? throw new ArgumentNullException(nameof(channel));
        _converter = converter ?? throw new ArgumentNullException(nameof(converter));
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _options = options ?? new MessageQueueOptions();
        _sendSlots = new SemaphoreSlim(_options.MaxPendingMessages, _options.MaxPendingMessages);
        _receiveSlots = new SemaphoreSlim(_options.MaxPendingMessages, _options.MaxPendingMessages);
        _frameReader = new LengthPrefixFrameReader(channel, _options.FrameTimeout, _options.MaxFrameLength);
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
    }

    /// <summary>Raised at most once when the receive loop or a channel error detects a disconnect. No reconnection is attempted.</summary>
    public event Action<DisconnectReason, Exception?>? Disconnected;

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

        // The message-channel path ignores InlineDispatch and always runs the queue dispatch
        // loop: receive callbacks fire on transport threads (e.g. the RUDP polling thread
        // shared by all sessions), so running the handler inline would let one slow handler
        // stall other sessions' receives, accepts, and limit enforcement.
        if (!_options.InlineDispatch || _messageChannel != null)
        {
            _ = Task.Run(DispatchLoopAsync);
        }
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

        _sendGate.Dispose();
        _dispatchGate.Dispose();

        // Fault the flush waits of items that never reached the wire.
        while (_sendQueue.TryDequeue(out PendingSend leftover))
        {
            leftover.Flush?.TrySetException(new InvalidOperationException("The pipeline has stopped; the message was not sent."));
        }

        // Loops catch ObjectDisposedException and exit quietly.
        _sendSlots.Dispose();
        _receiveSlots.Dispose();
        _frameReader?.Dispose();
        _cts.Dispose();
    }

    private async Task EnqueueAsync(object message, SendOptions? options, TaskCompletionSource<bool>? flush)
    {
        if (message is null) throw new ArgumentNullException(nameof(message));
        if (_stopped != 0) throw new InvalidOperationException("Cannot send: the pipeline has stopped.");

        try
        {
            await _sendSlots.WaitAsync(_cts.Token).ConfigureAwait(false); // backpressure: wait for a free slot
        }
        catch (OperationCanceledException)
        {
            throw new InvalidOperationException("Cannot send: the pipeline has stopped.");
        }
        catch (ObjectDisposedException)
        {
            throw new InvalidOperationException("Cannot send: the pipeline has stopped.");
        }

        if (_stopped != 0)
        {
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

        _sendQueue.Enqueue(new PendingSend(message, options, flush));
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

        while (_sendQueue.TryDequeue(out PendingSend item))
        {
            int frameStart = writer.WrittenCount;
            try
            {
                writer.GetSpan(LengthPrefixFramer.HeaderSize);
                writer.Advance(LengthPrefixFramer.HeaderSize);
                _converter.Serialize(item.Message, writer);

                int payloadLength = writer.WrittenCount - frameStart - LengthPrefixFramer.HeaderSize;
                ValidatePayloadLength(payloadLength);
                BinaryPrimitives.WriteInt32LittleEndian(writer.GetWritableSpan().Slice(frameStart), payloadLength);
            }
            catch (Exception e)
            {
                // Serialization/validation failure — rewind the partial frame and isolate only
                // this item; keep sending the rest.
                writer.RewindTo(frameStart);
                IsolateFailedSend(item, e);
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

        try
        {
            await _byteChannel!.WriteAsync(writer.WrittenMemory, _cts.Token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            foreach (PendingSend pending in _batch)
            {
                pending.Flush?.TrySetException(e);
            }

            throw;
        }

        // Complete flushes before releasing slots — caller completion is guaranteed even if
        // Dispose disposes _sendSlots in between.
        foreach (PendingSend pending in _batch)
        {
            pending.Flush?.TrySetResult(true);
        }

        _sendSlots.Release(_batch.Count); // one release per batch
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
                    writer.Clear();

                    try
                    {
                        _converter.Serialize(item.Message, writer);

                        // Empty payload / over limit — enforce the same contract as the receiver
                        // (reject before deserialization) at send time, so this item is isolated
                        // locally instead of the peer dropping the connection (same validation
                        // as the byte path).
                        ValidatePayloadLength(writer.WrittenCount);
                    }
                    catch (Exception e)
                    {
                        // Serialization/validation failure — isolate this item and keep sending.
                        IsolateFailedSend(item, e);
                        continue;
                    }

                    try
                    {
                        await _messageChannel!.SendAsync(writer.WrittenMemory, item.Options, _cts.Token).ConfigureAwait(false);
                        item.Flush?.TrySetResult(true); // flush first — caller completion survives a lost slot release in a Dispose race
                        _sendSlots.Release();
                    }
                    catch (Exception e)
                    {
                        item.Flush?.TrySetException(e);
                        throw;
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

                object message = _converter.Deserialize(frame.Span);
                await DispatchReceivedAsync(message).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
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

    private void OnMessageChannelReceived(ReadOnlyMemory<byte> payload)
    {
        if (_stopped != 0)
        {
            return;
        }

        object message;
        try
        {
            // Enforce the same frame limit as the byte path: LiteNetLib's reassembly has no
            // practical cap of its own (MaxFragmentsCount ≈ 90MB), so the default limit must
            // be enforced here for the receive-amplification defense to hold on RUDP.
            // Over-limit payloads are rejected before deserialization (fail closed).
            if (payload.Length > _options.MaxFrameLength)
            {
                throw new InvalidDataException(
                    $"Message length {payload.Length} exceeds the limit of {_options.MaxFrameLength}.");
            }

            message = _converter.Deserialize(payload.Span);
        }
        catch (Exception e)
        {
            RequestDisconnect(DisconnectReason.Error, e);
            return;
        }

        // Message channels ignore InlineDispatch and always queue (see Start): receive
        // callbacks may run on transport threads shared across sessions, so the handler
        // must not run inline.
        _ = EnqueueForDispatchAsync(message);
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
        // disconnect (flow control). The byte-channel path never gets here — its receive loop
        // awaits this call sequentially, so concurrent waits never exceed 1 and the existing
        // backpressure (stopping further reads) applies.
        int waiting = Interlocked.Increment(ref _pendingReceives);
        if (waiting > _options.MaxPendingMessages)
        {
            Interlocked.Decrement(ref _pendingReceives);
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
    }

    private async Task DispatchLoopAsync()
    {
        try
        {
            while (true)
            {
                await _dispatchGate.WaitAsync(_cts.Token).ConfigureAwait(false);

                int count = 0;
                while (_receiveQueue.TryDequeue(out object? message))
                {
                    count++;
                    try
                    {
                        _handler.HandleMessage(message);
                    }
                    catch (Exception e)
                    {
                        Trace.TraceError($"Handler exception — isolated, continuing: {e}");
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
            while (_receiveQueue.TryDequeue(out object? message))
            {
                leftover++;
                try
                {
                    _handler.HandleMessage(message);
                }
                catch (Exception e)
                {
                    Trace.TraceError($"Handler exception — isolated, continuing: {e}");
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

        Disconnected?.Invoke(reason, exception);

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

    /// <summary>Isolates a single send item: faults its flush, returns its slot, and logs a diagnostic. The send loop continues.</summary>
    private void IsolateFailedSend(PendingSend item, Exception e)
    {
        item.Flush?.TrySetException(e);
        ReleaseSlotQuietly();
        Trace.TraceError($"Serialization failed — item isolated, continuing: {e}");
    }

    private void DrainSendQueueFaulted()
    {
        InvalidOperationException error = new("The pipeline has stopped; the message was not sent.");
        while (_sendQueue.TryDequeue(out PendingSend leftover))
        {
            leftover.Flush?.TrySetException(error);
        }
    }

    private readonly struct PendingSend
    {
        public PendingSend(object message, SendOptions? options, TaskCompletionSource<bool>? flush)
        {
            Message = message;
            Options = options;
            Flush = flush;
        }

        public object Message { get; }
        public SendOptions? Options { get; }
        public TaskCompletionSource<bool>? Flush { get; }
    }
}
