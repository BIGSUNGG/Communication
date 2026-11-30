using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Channels;
using Communication.Shared.Connection;
using Communication.Shared.Messages;
using Communication.Shared.Observability;
using Communication.Shared.Streaming;

namespace Communication.Shared.Sessions;

/// <summary>
/// Base implementation of a session that owns a <see cref="MessagePipeline"/> and its channel.
/// Transport packages derive from this class to build sessions; apps create those sessions
/// directly on top of a channel.
/// </summary>
public abstract class Session : ISession
{
    private readonly IDisposable _channel;
    private readonly object _disconnectGate = new();
    private EventHandler<DisconnectedEventArgs>? _disconnectedSubscribers;
    private DisconnectedEventArgs? _finalDisconnectArgs;
    private MessagePipeline? _pipeline;
    private static long s_sessionSequence;

    // 0 = connected, 1 = disconnected (notification done or in progress).
    // Guarded by _disconnectGate — never read or written outside the lock, so the flag, the replay
    // arguments and the subscriber snapshot always change as one atomic state transition.
    private int _disconnected;

    /// <param name="channel">The channel the session owns and disposes.</param>
    protected Session(IDisposable channel)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        SessionId = Interlocked.Increment(ref s_sessionSequence);
        SessionIdText = SessionId.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Process-wide monotonic session id — for logs and metric tags (never reused within a process).</summary>
    public long SessionId { get; }

    /// <summary>Invariant-culture text of <see cref="SessionId"/>, cached because metric tags must not allocate per observation.</summary>
    protected string SessionIdText { get; }

    /// <summary>Messages this session handed to the transport (both send paths).</summary>
    public long SentCount => _pipeline?.SentCount ?? 0;

    /// <summary>Messages deserialized and dispatched to the handler.</summary>
    public long ReceivedCount => _pipeline?.ReceivedCount ?? 0;

    /// <summary>Messages isolated instead of sent — the session stays connected.</summary>
    public long SendFailedCount => _pipeline?.SendFailedCount ?? 0;

    /// <summary>Received messages rejected before dispatch.</summary>
    public long DroppedCount => _pipeline?.DroppedCount ?? 0;

    /// <summary>Messages queued for sending but not yet written or isolated.</summary>
    public long PendingMessages => _pipeline?.PendingMessages ?? 0;

    /// <summary>Serialized payload bytes queued for sending — <c>0</c> unless the send budget is set.</summary>
    public long PendingBytes => _pipeline?.PendingBytes ?? 0;

    /// <summary>
    /// Disconnect notification — exactly once per session. **Replayed immediately to late
    /// subscribers (anyone subscribing after the disconnect)**, so no app misses the event due
    /// to subscription timing. Subscriber exceptions are isolated (Trace).
    /// </summary>
    public event EventHandler<DisconnectedEventArgs>? Disconnected
    {
        add
        {
            if (value is null)
            {
                return;
            }

            DisconnectedEventArgs? replay = null;
            lock (_disconnectGate)
            {
                if (_disconnected != 0)
                {
                    // Already disconnected — replay instantly instead of adding to the subscriber
                    // list (no duplicates). The replay arguments are published while the flag is
                    // set, so they are never null here.
                    replay = _finalDisconnectArgs;
                }
                else
                {
                    _disconnectedSubscribers += value; // still alive — deliver once via the normal raise path
                }
            }

            if (replay is not null)
            {
                InvokeIsolated(value, replay);
            }
        }

        remove
        {
            lock (_disconnectGate)
            {
                _disconnectedSubscribers -= value;
            }
        }
    }

    public bool IsConnected()
    {
        lock (_disconnectGate)
        {
            if (_disconnected != 0)
            {
                return false;
            }
        }

        // Checked outside the lock: the channel has its own state and must not be probed while
        // the disconnect transition holds the gate.
        return _pipeline?.IsChannelConnected ?? false;
    }

    /// <summary>Attaches the send pipeline and starts the receive loop. Call once, from the derived constructor.</summary>
    protected void AttachPipeline(MessagePipeline pipeline)
    {
        if (pipeline is null) throw new ArgumentNullException(nameof(pipeline));
        if (_pipeline != null) throw new InvalidOperationException("The pipeline can only be attached once.");

        _pipeline = pipeline;
        pipeline.Disconnected += OnPipelineDisconnected;
        CommunicationMetrics.SessionOpened(pipeline.Transport);
        pipeline.Start();
    }

    public Task SendAsync(object message) => SendAsync(message, null);

    public Task SendAsync(object message, SendOptions? options)
    {
        MessagePipeline? pipeline = GetLivePipeline();
        if (pipeline is null)
        {
            return Task.FromException(NoLivePipelineException());
        }

        return pipeline.SendAsync(message, options);
    }

    public Task SendAndFlushAsync(object message, SendOptions? options = null, CancellationToken cancellationToken = default)
    {
        MessagePipeline? pipeline = GetLivePipeline();
        if (pipeline is null)
        {
            return Task.FromException(NoLivePipelineException());
        }

        return pipeline.SendAndFlushAsync(message, options, cancellationToken);
    }

    public void Disconnect() => MarkDisconnected(DisconnectReason.Local, null);

    /// <summary>
    /// Raised when the peer opens a stream on this session. Active only when the session's
    /// <see cref="MessageQueueOptions.Streams"/> is set — the pipeline owns the event, the session
    /// forwards it so callers need not reach past the session.
    /// </summary>
    public event EventHandler<StreamOpenedEventArgs>? StreamOpened
    {
        add
        {
            _pipeline!.StreamOpened += value;
        }

        remove
        {
            _pipeline!.StreamOpened -= value;
        }
    }

    /// <summary>
    /// Opens a flow-controlled stream to the peer. Requires <see cref="MessageQueueOptions.Streams"/> on this
    /// session's transport options.
    /// </summary>
    /// <exception cref="NotSupportedException">Streaming is not enabled on this session.</exception>
    public Task<IStreamHandle> OpenStreamAsync(string route, StreamOptions? options = null, CancellationToken cancellationToken = default)
    {
        MessagePipeline? pipeline = GetLivePipeline();
        if (pipeline is null)
        {
            return Task.FromException<IStreamHandle>(NoLivePipelineException());
        }

        return pipeline.OpenStreamAsync(route, options, cancellationToken);
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposing)
        {
            return;
        }

        MarkDisconnected(DisconnectReason.Local, null);
    }

    /// <summary>
    /// Records the disconnect, disposes the pipeline and channel, then raises
    /// <see cref="Disconnected"/> exactly once. Repeat calls are ignored.
    /// </summary>
    protected void MarkDisconnected(DisconnectReason reason, Exception? exception)
    {
        // The whole state transition runs under one lock: the replay arguments are published
        // *before* the flag, and the subscriber snapshot is taken in the same critical section.
        // A subscriber racing in between therefore either lands in the snapshot (normal raise) or
        // sees the flag together with non-null replay arguments (instant replay) — never a lost
        // notification.
        DisconnectedEventArgs args = new(reason, exception);
        EventHandler<DisconnectedEventArgs>? subscribers;
        MessagePipeline? pipeline = _pipeline;
        lock (_disconnectGate)
        {
            if (_disconnected != 0)
            {
                return; // exactly-once — a repeat call is ignored
            }

            _finalDisconnectArgs = args; // replay state published before the flag
            _disconnected = 1;
            subscribers = _disconnectedSubscribers; // snapshot under the same lock
        }

        try
        {
            _pipeline?.Dispose();
        }
        catch
        {
            // Teardown failure must not block the notification.
        }

        if (pipeline is not null)
        {
            CommunicationMetrics.SessionClosed(pipeline.Transport);
        }

        try
        {
            _channel.Dispose();
        }
        catch
        {
            // Same as above.
        }

        // Raise after teardown — subscribers observe an already-torn-down session (existing order preserved).
        if (subscribers is null)
        {
            return;
        }

        foreach (Delegate subscriber in subscribers.GetInvocationList())
        {
            InvokeIsolated((EventHandler<DisconnectedEventArgs>)subscriber, args);
        }
    }

    /// <summary>Invokes subscribers one by one — a throwing subscriber is isolated from the rest (Trace).</summary>
    private void InvokeIsolated(EventHandler<DisconnectedEventArgs> handler, DisconnectedEventArgs args)
    {
        try
        {
            handler(this, args);
        }
        catch (Exception e)
        {
            Trace.TraceError($"Disconnected subscriber exception — isolated, continuing: {e}");
        }
    }

    private MessagePipeline? GetLivePipeline()
    {
        // _pipeline is assigned once during construction (AttachPipeline), so only the disconnect
        // flag needs the gate — an uncontended Monitor acquisition.
        lock (_disconnectGate)
        {
            return _disconnected != 0 ? null : _pipeline;
        }
    }

    /// <summary>The exception returned when no live pipeline exists — distinguishes disconnect from never-attached (returned as a faulted task, not thrown synchronously).</summary>
    private InvalidOperationException NoLivePipelineException()
    {
        lock (_disconnectGate)
        {
            return _disconnected != 0
                ? SendAfterDisconnectException()
                : new InvalidOperationException("The session has no attached pipeline.");
        }
    }

    private static InvalidOperationException SendAfterDisconnectException()
        => new("Cannot send: the session is disconnected.");

    private void OnPipelineDisconnected(DisconnectReason reason, Exception? exception)
        => MarkDisconnected(reason, exception);
}
