namespace Communication.Shared.Streaming;

/// <summary>
/// Why a stream was reset. Carried on the wire in the <c>Reset</c> frame, so both ends observe the same
/// reason.
/// </summary>
public enum StreamAbortReason
{
    /// <summary>An application called <see cref="IStreamHandle.Abort"/> or disposed the handle.</summary>
    Aborted = 1,

    /// <summary>The stream exceeded <see cref="StreamOptions.MaxStreamBytes"/> or <see cref="StreamOptions.MaxTotalBytes"/> (fail closed).</summary>
    TooLarge = 2,

    /// <summary>The inbound route is not in <see cref="StreamOptions.AllowedRoutes"/> or is longer than <see cref="StreamOptions.MaxRouteLength"/>.</summary>
    RouteRejected = 3,

    /// <summary>The peer already has <see cref="StreamOptions.MaxConcurrentStreams"/> streams open on this connection.</summary>
    TooManyStreams = 4,

    /// <summary>A stream frame broke the protocol (duplicate id, inconsistent length, unknown state).</summary>
    ProtocolError = 5,

    /// <summary>The peer sent more data than the granted window allows.</summary>
    WindowExceeded = 6,

    /// <summary>The connection ended (local only — never sent, because the wire is already gone).</summary>
    Disconnected = 7,
}
