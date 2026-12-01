using System;

namespace Communication.Shared.Connection;

/// <summary>Arguments for <c>ISession.Disconnected</c>. Delivered exactly once per session.</summary>
public sealed class DisconnectedEventArgs : EventArgs
{
    public DisconnectedEventArgs(DisconnectReason reason, Exception? exception = null)
    {
        Reason = reason;
        Exception = exception;
    }

    /// <summary>The disconnect cause.</summary>
    public DisconnectReason Reason { get; }

    /// <summary>The exception behind <see cref="Reason"/>. Non-null for <see cref="DisconnectReason.Error"/>,
    /// <see cref="DisconnectReason.Timeout"/> on the byte-channel (TCP) path (<see cref="TimeoutException"/>),
    /// <see cref="DisconnectReason.FlowControl"/> (<see cref="InvalidOperationException"/>, on every path — including a
    /// flow-control disconnect raised by the transport itself: RUDP DTLS inbound-queue cap, whose message names the cap
    /// and the offending record size, because the transport cause is latched together with the reason), and
    /// <see cref="DisconnectReason.RateLimit"/> under <c>ReceiveLimitPolicy.Disconnect</c>
    /// (<see cref="InvalidOperationException"/>). <c>null</c> for a clean <see cref="DisconnectReason.Local"/> or
    /// <see cref="DisconnectReason.Remote"/> close.</summary>
    public Exception? Exception { get; }
}
