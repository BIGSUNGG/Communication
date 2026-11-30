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

    /// <summary>The exception behind <see cref="Reason"/> when it is <see cref="DisconnectReason.Error"/>.
    /// <see cref="DisconnectReason.Timeout"/> on the byte-channel (TCP) path (<see cref="TimeoutException"/>) and
    /// <see cref="DisconnectReason.FlowControl"/> on every path (<see cref="InvalidOperationException"/>) also carry
    /// their causing exception — including a flow-control disconnect raised by the transport itself (RUDP DTLS
    /// inbound-queue cap, whose message names the cap and the offending record size), because the transport cause is
    /// latched together with the reason. Otherwise (a clean local, remote or timeout close) <c>null</c>.</summary>
    public Exception? Exception { get; }
}
