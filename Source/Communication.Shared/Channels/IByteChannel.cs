using System;
using System.Threading;
using System.Threading.Tasks;

namespace Communication.Shared.Channels;

/// <summary>
/// A byte-stream channel. Provides no message boundaries; framing is handled upstream
/// (<c>MessagePipeline</c> + framer).
/// </summary>
public interface IByteChannel : IDisposable
{
    /// <summary>Connection state as observed by the transport layer. A secondary disconnect signal — the session makes the final call.</summary>
    bool IsConnected { get; }

    /// <summary>
    /// Reads bytes into the buffer. Returning 0 = end of stream (remote close).
    /// </summary>
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default);

    /// <summary>Writes the entire buffer to the stream.</summary>
    ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default);
}
