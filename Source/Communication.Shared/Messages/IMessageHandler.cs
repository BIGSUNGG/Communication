namespace Communication.Shared.Messages;

/// <summary>
/// Handler for received messages. Synchronous contract — offload long work in app code.
/// Does not deal with disconnects; observe the session's <c>Disconnected</c> event instead.
/// </summary>
public interface IMessageHandler
{
    void HandleMessage(object message);
}
