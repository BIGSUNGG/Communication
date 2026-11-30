using System;
using Communication.Shared.Connection;

namespace Communication.Network.RUDP;

/// <summary>
/// Internal contract for disconnect notification on RUDP-family channels — implemented by both
/// <see cref="RudpMessageChannel"/> (plaintext) and the TLS wrapper channel (ciphertext), so
/// <see cref="RudpSession"/> can subscribe without referencing concrete types.
/// </summary>
/// <remarks>
/// The contract is a subscribe method, not an event — the session, as channel owner, keeps the
/// subscription for its whole lifetime so removal is unnecessary; this also sidesteps the
/// implicit-interface-implementation constraint on internal events (which must be public).
/// </remarks>
internal interface IRudpTransportEvents
{
    /// <summary>
    /// Adds a peer-disconnect subscription. The <c>Session</c>-side guard ensures once per session.
    /// The exception is the transport-side cause when the transport has one (inbound cap exceeded,
    /// receive-pump failure); a normal close (<see cref="DisconnectReason.Local"/>/<see cref="DisconnectReason.Remote"/>) carries <c>null</c>.
    /// </summary>
    void AddTransportDisconnectedHandler(Action<DisconnectReason, Exception?> handler);

    /// <summary>Called right after subscribing — consumes a disconnect that happened before subscription (exactly once across the event and latch paths).</summary>
    bool TryConsumeLatchedDisconnect(out DisconnectReason reason, out Exception? exception);
}
