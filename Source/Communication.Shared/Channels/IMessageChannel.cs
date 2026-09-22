using System;
using System.Threading;
using System.Threading.Tasks;

namespace Communication.Shared.Channels;

/// <summary>
/// A message-oriented channel. The transport preserves message boundaries, so no framer is
/// needed (e.g. RUDP).
/// </summary>
public interface IMessageChannel : IDisposable
{
    /// <summary>Connection state as observed by the transport layer.</summary>
    bool IsConnected { get; }

    /// <summary>Sends a single payload. <paramref name="options"/> are interpreted by the implementation (e.g. reliability).</summary>
    ValueTask SendAsync(ReadOnlyMemory<byte> payload, SendOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Received-message notification. The implementation decides the calling thread (callback/pump).
    /// The delivered payload is valid only inside the callback.
    /// </summary>
    event Action<ReadOnlyMemory<byte>>? MessageReceived;
}
