namespace Communication.Shared.Messages;

/// <summary>
/// The transport refused one message because its outbound queue for the peer is saturated (for
/// RUDP, the reliable packet queue reached <c>RudpTransportOptions.MaxPendingReliablePackets</c>).
/// The pipeline isolates the message — it raises <see cref="MessagePipeline.SendFailed"/> and stays
/// connected — because a slow peer must not be able to kill its own session.
/// </summary>
public sealed class SendRejectedException : Exception
{
    /// <param name="message">Description of the refusal, including the peer and the cap.</param>
    public SendRejectedException(string message) : base(message)
    {
    }
}
