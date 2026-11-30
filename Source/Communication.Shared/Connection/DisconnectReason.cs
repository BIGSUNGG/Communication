namespace Communication.Shared.Connection;

/// <summary>Why a session disconnected.</summary>
public enum DisconnectReason
{
    /// <summary>An explicit local <c>Disconnect()</c> call or Dispose.</summary>
    Local,

    /// <summary>The peer closed the connection (end of stream, peer disconnect).</summary>
    Remote,

    /// <summary>An I/O or protocol error.</summary>
    Error,

    /// <summary>The frame completion deadline expired (read idle timeout).</summary>
    Timeout,

    /// <summary>Flow control — receiving fell behind and exceeded the declared backpressure cap (fail-closed disconnect).</summary>
    FlowControl,

    /// <summary>
    /// Inbound rate limit exceeded under <c>ReceiveLimitPolicy.Disconnect</c> (COM-F09). Only produced by
    /// a pipeline configured with a receive rate limit; the default configuration never reports it.
    /// </summary>
    RateLimit,
}
