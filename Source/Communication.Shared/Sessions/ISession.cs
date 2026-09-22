using System;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Channels;
using Communication.Shared.Connection;

namespace Communication.Shared.Sessions;

/// <summary>
/// Public contract of a connection-oriented message session. Created by the app; observe
/// disconnects exclusively via the <see cref="Disconnected"/> event.
/// </summary>
public interface ISession : IDisposable
{
    /// <summary>Enqueues a message. Fire-and-forget: returns as soon as the message is queued.</summary>
    Task SendAsync(object message);

    /// <summary>Enqueues a message. <paramref name="options"/> are interpreted by the transport implementation.</summary>
    Task SendAsync(object message, SendOptions? options);

    /// <summary>Enqueues the message and waits until it has been written to the wire.</summary>
    Task SendAndFlushAsync(object message, SendOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Disconnects locally. <c>Disconnected(Local)</c> is raised exactly once.</summary>
    void Disconnect();

    /// <summary>Whether the session is connected, considering both the local disconnect flag and the transport state.</summary>
    bool IsConnected();

    /// <summary>Disconnect notification. Raised once per session with the cause (<see cref="DisconnectReason"/>). There is no reconnection event.</summary>
    event EventHandler<DisconnectedEventArgs>? Disconnected;
}
