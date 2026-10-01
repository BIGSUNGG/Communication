using System;
using Communication.Shared.Channels;
using Communication.Shared.Messages;
using Communication.Shared.Sessions;

namespace Communication.IPC.Stream;

/// <summary>
/// Named-pipe session. Created by the app directly on top of a channel —
/// <c>new IpcSession(connector.Channel!, converter, s => new MyHandler(s))</c>.
/// </summary>
public class IpcSession : Session
{
    /// <param name="channel">A channel obtained from connect/accept. Owned by the session.</param>
    /// <param name="converter">The message serializer.</param>
    /// <param name="handlerFactory">Factory creating this session's handler.</param>
    /// <param name="queueOptions">Queue/dispatch options.</param>
    public IpcSession(
        IByteChannel channel,
        IMessageConverter converter,
        Func<ISession, IMessageHandler> handlerFactory,
        MessageQueueOptions? queueOptions = null)
        : base(channel)
    {
        if (converter is null) throw new ArgumentNullException(nameof(converter));
        if (handlerFactory is null) throw new ArgumentNullException(nameof(handlerFactory));

        AttachPipeline(new MessagePipeline(channel, converter, handlerFactory(this), queueOptions));
    }
}
