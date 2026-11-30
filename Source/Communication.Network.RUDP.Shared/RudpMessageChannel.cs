using System;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Channels;
using LiteNetLib;
using SharedDisconnectReason = Communication.Shared.Connection.DisconnectReason;

namespace Communication.Network.RUDP;

/// <summary>
/// Message-oriented channel for one peer. Wraps a LiteNetLib peer; the transport preserves
/// message boundaries, so no framer is needed. Apps never construct this type directly —
/// receive it via <c>RudpConnector.Channel</c> or <c>RudpListener.Accepted</c>.
/// </summary>
public sealed class RudpMessageChannel : IMessageChannel, IRudpTransportEvents
{
    private readonly NetPeer _peer;
    private readonly RudpNetHost _host;
    private readonly bool _ownsHost; // true only on the client channel — tears down the host (polling thread + NetManager) too
    private SharedDisconnectReason _latchedReason; // latched disconnect reason from before session creation — written before the flag
    private Exception? _latchedException; // latched transport cause — published with the reason, also before the flag
    private int _latchedDisconnect; // 0 = none, 1 = a disconnect happened with no subscriber
    private int _disposed; // 0 = usable, 1 = disposed

    internal RudpMessageChannel(RudpNetHost host, NetPeer peer, bool ownsHost)
    {
        _host = host;
        _peer = peer;
        _ownsHost = ownsHost;
    }

    /// <summary>
    /// Connection state as seen by the transport. <c>true</c> only when the channel is not
    /// disposed and the peer is <c>Connected</c>.
    /// </summary>
    public bool IsConnected
        => Volatile.Read(ref _disposed) == 0 && _peer.ConnectionState == ConnectionState.Connected;

    /// <summary>
    /// Received-message notification. Raised on the RUDP host's polling thread; the payload is
    /// valid only inside the callback.
    /// </summary>
    public event Action<ReadOnlyMemory<byte>>? MessageReceived;

    /// <summary>
    /// Peer disconnect notification. <c>RudpSession</c> subscribes and forwards it to
    /// <c>Session.Disconnected</c> — the message-channel path has no receive loop, so this
    /// notification is what delivers remote disconnects. The exception is the transport-side
    /// cause when one exists (fail-closed cap, pump failure).
    /// </summary>
    internal event Action<SharedDisconnectReason, Exception?>? TransportDisconnected;

    /// <summary>Proxy for adding a session subscription — explicit <see cref="IRudpTransportEvents"/> implementation.</summary>
    void IRudpTransportEvents.AddTransportDisconnectedHandler(Action<SharedDisconnectReason, Exception?> handler)
        => TransportDisconnected += handler;

    internal int PeerId => _peer.Id;

    /// <summary>
    /// Sends a single payload with the given delivery method. When <paramref name="options"/> is
    /// <c>null</c> or not <see cref="RudpSendOptions"/>, sends as
    /// <see cref="RudpDeliveryMethod.ReliableOrdered"/>.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// Attempting to send an over-MTU payload with a non-fragmenting method
    /// (<see cref="RudpDeliveryMethod.Sequenced"/>, <see cref="RudpDeliveryMethod.ReliableSequenced"/>,
    /// <see cref="RudpDeliveryMethod.Unreliable"/>). Fails immediately instead of silently dropping.
    /// </exception>
    /// <exception cref="Communication.Shared.Messages.SendRejectedException">
    /// The reliable send queue for this peer already holds <c>RudpTransportOptions.MaxPendingReliablePackets</c>
    /// packets — the message is <b>not</b> sent (backpressure). The session stays up.
    /// </exception>
    /// <remarks>
    /// The <c>MessagePipeline</c> send loop treats a transport refusal as a per-item failure: the
    /// item's flush is faulted and the failure is reported through <c>MessagePipeline.SendFailed</c>
    /// (the refusal is not escalated to a disconnect — one saturated peer must not cost the session).
    /// </remarks>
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

        // Even before Dispose, in the instant the peer is already gone, the LiteNetLib send
        // would silently drop — fail fast instead of staying silent so the sender observes the
        // loss (channel error → session disconnect).
        if (_peer.ConnectionState != ConnectionState.Connected)
        {
            return Faulted(new InvalidOperationException("Cannot send: the peer is not connected."));
        }

        RudpDeliveryMethod requested = (options as RudpSendOptions)?.DeliveryMethod ?? RudpDeliveryMethod.ReliableOrdered;

        DeliveryMethod method;
        try
        {
            method = ToDeliveryMethod(requested);
        }
        catch (Exception e)
        {
            return Faulted(e);
        }

        // Fragmentable methods (ReliableOrdered/ReliableUnordered) get no size check.
        if (!CanFragment(method))
        {
            int limit = _peer.GetMaxSinglePacketSize(method);
            if (payload.Length > limit)
            {
                return Faulted(new ArgumentException(
                    $"Delivery method {requested} does not support fragmentation; the payload must be at most {limit} bytes (got {payload.Length}). " +
                    $"Send larger messages with {nameof(RudpDeliveryMethod.ReliableOrdered)} or {nameof(RudpDeliveryMethod.ReliableUnordered)}."));
            }
        }

        // Reliable sends queue inside LiteNetLib and are drained by the shared polling thread; a
        // peer that stops draining would otherwise grow that queue without bound (LiteNetLib has
        // no byte counter for it). Bound it in packets: at the cap the send fails locally instead
        // of queueing more, so the failure costs one message instead of the whole session.
        if (_host.MaxPendingReliablePackets is { } pendingCap)
        {
            int pending = PendingReliablePackets(method);
            if (pending >= pendingCap)
            {
                return Faulted(new Communication.Shared.Messages.SendRejectedException(
                    $"Cannot send: the reliable send queue for peer {_peer.Id} already holds {pending} packets (cap {pendingCap}). " +
                    "The message was not queued — retry once the peer drains its queue, or raise RudpTransportOptions.MaxPendingReliablePackets."));
            }
        }

        try
        {
            _peer.Send(payload.Span, 0, method);
            return default;
        }
        catch (Exception e)
        {
            return Faulted(e);
        }
    }

    /// <summary>Disconnects the peer and reclaims the channel from the host. Repeat calls are ignored.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Session-owned path: the session already recorded the Local disconnect, so this
        // notification hits the exactly-once guard and is ignored.
        _host.ReleaseChannel(this, SharedDisconnectReason.Local);

        try
        {
            _peer.Disconnect();
        }
        catch
        {
            // A disconnect failure must not block cleanup.
        }

        if (_ownsHost)
        {
            _host.Dispose(); // NetManager.Stop(true) emits the disconnect message, then the thread is torn down
        }
    }

    /// <summary>Delivers a receive from the host's polling thread. The payload is valid only inside the callback.</summary>
    internal void DeliverReceived(ReadOnlyMemory<byte> payload) => MessageReceived?.Invoke(payload);

    /// <summary>Delivers a peer disconnect from the host. The <c>Session</c>-side guard ensures once per session.</summary>
    internal void NotifyTransportDisconnected(SharedDisconnectReason reason, Exception? exception = null)
    {
        _latchedReason = reason;
        _latchedException = exception; // latch the cause too, so the session-creation window does not downgrade it to null
        Volatile.Write(ref _latchedDisconnect, 1);
        TransportDisconnected?.Invoke(reason, exception);
    }

    /// <summary>Called right after subscribing — consumes a disconnect that happened before subscription (exactly once across the event and latch paths).</summary>
    bool IRudpTransportEvents.TryConsumeLatchedDisconnect(out SharedDisconnectReason reason, out Exception? exception)
    {
        // Consume the flag first: the writer publishes the reason *before* setting the flag, so
        // reading the reason after a successful exchange can never return the default value (R40).
        if (Interlocked.Exchange(ref _latchedDisconnect, 0) != 1)
        {
            reason = SharedDisconnectReason.Local; // not consumed — the caller ignores it
            exception = null;
            return false;
        }

        reason = _latchedReason;
        exception = _latchedException;
        return true;
    }

    /// <summary>Whether the method supports fragmentation — in LiteNetLib only ReliableOrdered/ReliableUnordered fragment.</summary>
    private static bool CanFragment(DeliveryMethod method)
        => method is DeliveryMethod.ReliableOrdered or DeliveryMethod.ReliableUnordered;

    /// <summary>
    /// Packets already waiting in the reliable queue this delivery method uses, or <c>-1</c> when
    /// the method is not queued reliably. LiteNetLib exposes the ordered and unordered reliable
    /// queues only (and no byte depth); <c>Unreliable</c>/<c>Sequenced</c> are never queued and
    /// <c>ReliableSequenced</c> keeps only its last packet, so neither can accumulate.
    /// </summary>
    private int PendingReliablePackets(DeliveryMethod method) => method switch
    {
        DeliveryMethod.ReliableOrdered => _peer.GetPacketsCountInReliableQueue(0, true),
        DeliveryMethod.ReliableUnordered => _peer.GetPacketsCountInReliableQueue(0, false),
        _ => -1,
    };

    // netstandard2.1 lacks ValueTask.FromException (.NET 5+) — build a faulted ValueTask via a Task.
    private static ValueTask Faulted(Exception error) => new(Task.FromException(error));

    private static DeliveryMethod ToDeliveryMethod(RudpDeliveryMethod method) => method switch
    {
        RudpDeliveryMethod.ReliableUnordered => DeliveryMethod.ReliableUnordered,
        RudpDeliveryMethod.Sequenced => DeliveryMethod.Sequenced,
        RudpDeliveryMethod.ReliableOrdered => DeliveryMethod.ReliableOrdered,
        RudpDeliveryMethod.ReliableSequenced => DeliveryMethod.ReliableSequenced,
        RudpDeliveryMethod.Unreliable => DeliveryMethod.Unreliable,
        _ => throw new ArgumentOutOfRangeException(nameof(method), method, "Unknown RUDP delivery method."),
    };
}
