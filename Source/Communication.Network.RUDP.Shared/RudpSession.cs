using System;
using Communication.Shared.Channels;
using Communication.Shared.Connection;
using Communication.Shared.Messages;
using Communication.Shared.Observability;
using Communication.Shared.Sessions;

namespace Communication.Network.RUDP;

/// <summary>
/// RUDP session. Created by the app directly on top of a channel —
/// <c>new RudpSession(connector.Channel!, converter, s => new MyHandler(s))</c>.
/// If construction fails, the channel passed in is disposed.
/// </summary>
/// <remarks>
/// The message-channel path has no receive loop, so remote disconnects cannot be detected on
/// its own. When the channel is RUDP-family (plaintext <see cref="RudpMessageChannel"/> or the
/// TLS wrapper — internally <c>IRudpTransportEvents</c>), this session subscribes to the peer
/// disconnect notification and forwards it to <see cref="Session.Disconnected"/> (cause:
/// <see cref="DisconnectReason.Remote"/> etc.).
/// </remarks>
public class RudpSession : Session
{
    /// <param name="channel">A message channel from connect/accept. Owned by the session.</param>
    /// <param name="converter">The message serializer.</param>
    /// <param name="handlerFactory">Factory creating this session's handler.</param>
    /// <param name="queueOptions">Queue/dispatch options.</param>
    public RudpSession(
        IMessageChannel channel,
        IMessageConverter converter,
        Func<ISession, IMessageHandler> handlerFactory,
        MessageQueueOptions? queueOptions = null)
        : base(channel)
    {
        if (converter is null) throw new ArgumentNullException(nameof(converter));
        if (handlerFactory is null) throw new ArgumentNullException(nameof(handlerFactory));

        // Subscribe to disconnect notifications BEFORE attaching the pipeline — the
        // notification path must be live even if receives start flowing right after attachment.
        IRudpTransportEvents? transportEvents = channel as IRudpTransportEvents;
        if (transportEvents is not null)
        {
            transportEvents.AddTransportDisconnectedHandler(OnTransportDisconnected);
        }

        try
        {
            AttachPipeline(new MessagePipeline(channel, converter, handlerFactory(this), queueOptions)
            {
                Transport = CommunicationMetrics.TransportRudp,
                SessionId = SessionIdText,
            });
        }
        catch
        {
            // The session never became usable, so the channel (peer slot, polling-thread entry) must
            // not leak. Give it back before the original exception propagates — `throw;` keeps the stack.
            DisposeChannelQuietly(channel);
            throw;
        }

        // If a disconnect already happened before subscribing (the accept → session-creation
        // window), consume it from the latch — this path's disconnect never arrives as an
        // event. The Session replay guarantee still delivers it to late app subscribers.
        if (transportEvents is not null && transportEvents.TryConsumeLatchedDisconnect(out DisconnectReason latched, out Exception? latchedException))
        {
            MarkDisconnected(latched, latchedException);
        }
    }

    // The transport's cause travels with the reason: whichever producer latches first (transport
    // fail-closed or the pipeline's flow-control path) must yield the same Disconnected contract.
    private void OnTransportDisconnected(DisconnectReason reason, Exception? exception)
        => MarkDisconnected(reason, exception);

    /// <summary>Closes the channel without masking the original construction failure.</summary>
    private static void DisposeChannelQuietly(IDisposable channel)
    {
        try
        {
            channel.Dispose();
        }
        catch
        {
            // A close failure must not replace the exception the caller has to see.
        }
    }
}
