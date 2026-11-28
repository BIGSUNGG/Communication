using System;
using Communication.Shared.Channels;
using Communication.Shared.Messages;
using Communication.Shared.Observability;
using Communication.Shared.Sessions;

namespace Communication.IPC.Stream;

/// <summary>
/// Named-pipe session. Created by the app directly on top of a channel —
/// <c>new IpcSession(connector.Channel!, converter, s => new MyHandler(s))</c>.
/// If construction fails, the channel passed in is disposed.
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

        try
        {
            AttachPipeline(new MessagePipeline(channel, converter, handlerFactory(this), queueOptions)
            {
                Transport = CommunicationMetrics.TransportIpc,
                SessionId = SessionIdText,
            });
        }
        catch
        {
            // The session never became usable, so the pipe handle (and the listener's cap slot) must
            // not leak. Give it back before the original exception propagates — `throw;` keeps the stack.
            DisposeChannelQuietly(channel);
            throw;
        }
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
