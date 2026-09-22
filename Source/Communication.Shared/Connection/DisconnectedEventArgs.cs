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
    /// On the byte-channel (TCP) path, <see cref="DisconnectReason.Timeout"/> (<see cref="TimeoutException"/>)
    /// and <see cref="DisconnectReason.FlowControl"/> (<see cref="InvalidOperationException"/>) also carry
    /// their causing exception. Otherwise (including RUDP transport disconnects) <c>null</c>.</summary>
    public Exception? Exception { get; }
}
