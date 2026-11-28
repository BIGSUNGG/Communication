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

    /// <summary>Messages this session handed to the transport (both send paths).</summary>
    /// <remarks>The default implementation returns <c>0</c> — a custom <see cref="ISession"/> implementation reports nothing unless it overrides it. Purely observational: nothing in the library reads it.</remarks>
    long SentCount => 0;

    /// <summary>Messages deserialized and dispatched to the handler.</summary>
    /// <remarks>Default implementation returns <c>0</c> (see <see cref="SentCount"/>).</remarks>
    long ReceivedCount => 0;

    /// <summary>Messages isolated instead of sent (serialization failure, over-limit payload, or a transport refusal such as peer queue saturation). The session stays connected.</summary>
    /// <remarks>Default implementation returns <c>0</c> (see <see cref="SentCount"/>).</remarks>
    long SendFailedCount => 0;

    /// <summary>Received messages rejected before dispatch (over limit, flow control, deserialize failure).</summary>
    /// <remarks>Default implementation returns <c>0</c> (see <see cref="SentCount"/>).</remarks>
    long DroppedCount => 0;

    /// <summary>Messages queued for sending but not yet written to the transport or isolated.</summary>
    /// <remarks>Default implementation returns <c>0</c> (see <see cref="SentCount"/>).</remarks>
    long PendingMessages => 0;

    /// <summary>
    /// Serialized payload bytes queued for sending. Always <c>0</c> unless <c>MessageQueueOptions.MaxPendingBytes</c>
    /// is set — the size of a queued message is only known when the send budget forces serialization at enqueue time.
    /// </summary>
    /// <remarks>Default implementation returns <c>0</c> (see <see cref="SentCount"/>).</remarks>
    long PendingBytes => 0;
}
