namespace Communication.Shared.Messages;

/// <summary>
/// Describes one outbound message that was isolated instead of sent (see
/// <see cref="MessagePipeline.SendFailed"/>). The session stays connected; only the message is lost.
/// </summary>
public sealed class SendFailureEventArgs : EventArgs
{
    /// <param name="error">The reason the message was dropped (serialization, length validation, or a transport refusal).</param>
    public SendFailureEventArgs(Exception error)
    {
        Error = error ?? throw new ArgumentNullException(nameof(error));
    }

    /// <summary>The reason the message was dropped.</summary>
    public Exception Error { get; }
}
