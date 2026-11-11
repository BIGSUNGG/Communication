using System;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Channels;

namespace Communication.IPC.Stream;

/// <summary>
/// Adapts a named-pipe <see cref="PipeStream"/> to <see cref="IByteChannel"/>.
/// The channel owns the pipe and closes it on Dispose — no message boundaries are
/// added here; the pipeline's length-prefix framing handles those, exactly as on TCP.
/// </summary>
public sealed class NamedPipeByteChannel : IByteChannel
{
    private readonly PipeStream _stream;
    private readonly Action? _onDispose;
    private int _disposed; // Interlocked latch — a double Dispose must not run the owner callback twice

    /// <summary>Wraps a connected pipe stream. Dispose closes it (severing the connection).</summary>
    public NamedPipeByteChannel(PipeStream stream)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
    }

    /// <summary>Extra cleanup hook invoked on Dispose (reclaims the listener's connection count — transport-package internal).</summary>
    internal NamedPipeByteChannel(PipeStream stream, Action onDispose)
        : this(stream)
    {
        _onDispose = onDispose ?? throw new ArgumentNullException(nameof(onDispose));
    }

    /// <summary>
    /// Best-effort connection signal (mirrors the TCP channel's <c>Socket.Connected</c> caveat):
    /// true until this channel is disposed or the pipe reports itself disconnected. Real death
    /// detection is read/write driven — a broken pipe surfaces as EOF/IO error in the pipeline.
    /// </summary>
    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && _stream.IsConnected;

    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => _stream.ReadAsync(buffer, cancellationToken);

    public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        => _stream.WriteAsync(buffer, cancellationToken);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _stream.Dispose();
        }
        catch
        {
            // An exception during closing must not block cleanup.
        }
        finally
        {
            // The hook runs regardless of close success — the connection-cap slot is always reclaimed.
            _onDispose?.Invoke();
        }
    }
}
