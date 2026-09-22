namespace Communication.Shared.Channels;

/// <summary>
/// Marker base type for send options. Field-free, so a plain send allocates nothing.
/// Per-stack options extend this type (e.g. <c>RudpSendOptions</c>).
/// </summary>
public class SendOptions
{
}
