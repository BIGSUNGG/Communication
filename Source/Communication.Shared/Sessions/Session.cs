using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Channels;
using Communication.Shared.Connection;
using Communication.Shared.Messages;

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
    private int _disconnected; // 0 = connected, 1 = disconnected (notification done or in progress)

    /// <param name="channel">The channel the session owns and disposes.</param>
    protected Session(IDisposable channel)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
    }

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
                if (Volatile.Read(ref _disconnected) != 0)
                {
                    replay = _finalDisconnectArgs; // already disconnected — replay instantly instead of adding to the subscriber list (no duplicates)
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

    public bool IsConnected() => Volatile.Read(ref _disconnected) == 0 && (_pipeline?.IsChannelConnected ?? false);

    /// <summary>Attaches the send pipeline and starts the receive loop. Call once, from the derived constructor.</summary>
    protected void AttachPipeline(MessagePipeline pipeline)
    {
        if (pipeline is null) throw new ArgumentNullException(nameof(pipeline));
        if (_pipeline != null) throw new InvalidOperationException("The pipeline can only be attached once.");

        _pipeline = pipeline;
        pipeline.Disconnected += OnPipelineDisconnected;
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
        if (Interlocked.Exchange(ref _disconnected, 1) != 0)
        {
            return;
        }

        DisconnectedEventArgs args = new(reason, exception);
        EventHandler<DisconnectedEventArgs>? subscribers;
        lock (_disconnectGate)
        {
            _finalDisconnectArgs = args; // for late-subscriber replay — finalized before raising (under lock)
            subscribers = _disconnectedSubscribers;
        }

        try
        {
            _pipeline?.Dispose();
        }
        catch
        {
            // Teardown failure must not block the notification.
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
        => Volatile.Read(ref _disconnected) != 0 ? null : _pipeline;

    /// <summary>The exception returned when no live pipeline exists — distinguishes disconnect from never-attached (returned as a faulted task, not thrown synchronously).</summary>
    private InvalidOperationException NoLivePipelineException()
        => Volatile.Read(ref _disconnected) != 0
            ? SendAfterDisconnectException()
            : new InvalidOperationException("The session has no attached pipeline.");

    private static InvalidOperationException SendAfterDisconnectException()
        => new("Cannot send: the session is disconnected.");

    private void OnPipelineDisconnected(DisconnectReason reason, Exception? exception)
        => MarkDisconnected(reason, exception);
}
