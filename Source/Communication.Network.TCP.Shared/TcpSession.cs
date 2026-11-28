using System;
using System.Runtime.CompilerServices;
using Communication.Shared.Channels;
using Communication.Shared.Messages;
using Communication.Shared.Observability;
using Communication.Shared.Sessions;

namespace Communication.Network.TCP;

/// <summary>
/// TCP session. Created by the app directly on top of a channel —
/// <c>new TcpSession(connector.Channel!, converter, s => new MyHandler(s))</c>.
/// If construction fails, the channel passed in is disposed.
/// </summary>
public class TcpSession : Session
{
    /// <param name="channel">A channel obtained from connect/accept. Owned by the session.</param>
    /// <param name="converter">The message serializer.</param>
    /// <param name="handlerFactory">Factory creating this session's handler.</param>
    /// <param name="queueOptions">Queue/dispatch options.</param>
    public TcpSession(
        IByteChannel channel,
        IMessageConverter converter,
        Func<ISession, IMessageHandler> handlerFactory,
        MessageQueueOptions? queueOptions = null)
        : base(channel)
    {
        if (converter is null) throw new ArgumentNullException(nameof(converter));
        if (handlerFactory is null) throw new ArgumentNullException(nameof(handlerFactory));

        try
        {
            AttachPipeline(new MessagePipeline(channel, converter, handlerFactory(this), queueOptions)
            {
                Transport = CommunicationMetrics.TransportTcp,
                SessionId = SessionIdText,
            });
        }
        catch
        {
            // The session never became usable, so the channel (socket + listener cap slot) must not
            // leak. Give it back before the original exception propagates — `throw;` keeps the stack.
            DisposeChannelQuietly(channel);
            throw;
        }

        // Lets the listener that accepted this channel stop the session on Stop/Dispose (R24) —
        // the listener hands out channels and never sees the sessions the app creates on top.
        TcpSessionRegistry.Register(channel, this);
    }

    /// <summary>Closes the channel without masking the original construction failure.</summary>
    private static void DisposeChannelQuietly(IByteChannel channel)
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

/// <summary>
/// Accepted channel → owning session registry. A listener hands out channels; the application creates
/// the session on top, so the listener cannot see the sessions it spawned on its own. A session
/// registers itself here (weakly keyed by its channel — no lifetime is extended) and the listener
/// looks the owner up when it stops, which is what makes "stopping the listener also stops accepted
/// sessions" possible without a public registration API. A channel has exactly one owner.
/// </summary>
internal static class TcpSessionRegistry
{
    private static readonly ConditionalWeakTable<IByteChannel, TcpSession> Owners = new();
    private static readonly object Gate = new();

    /// <summary>Records <paramref name="session"/> as the owner of <paramref name="channel"/> (the latest registration wins).</summary>
    public static void Register(IByteChannel channel, TcpSession session)
    {
        lock (Gate)
        {
            Owners.Remove(channel);
            Owners.Add(channel, session);
        }
    }

    /// <summary>The session that owns <paramref name="channel"/>, or <c>null</c> when the app never created one.</summary>
    public static TcpSession? FindOwner(IByteChannel channel)
        => Owners.TryGetValue(channel, out TcpSession session) ? session : null;
}
