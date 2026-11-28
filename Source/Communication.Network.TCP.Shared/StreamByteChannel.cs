using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Channels;

namespace Communication.Network.TCP;

/// <summary>
/// Adapts a <see cref="TcpClient"/>/<see cref="NetworkStream"/> to <see cref="IByteChannel"/>.
/// The channel owns the connection resources and closes them on Dispose. The TLS path wraps
/// an authenticated <see cref="Stream"/> (<c>SslStream</c>) and the raw socket directly.
/// </summary>
public sealed class StreamByteChannel : IByteChannel
{
    private readonly TcpClient? _client; // set only on the TcpClient-based path
    private readonly Stream _stream;
    private readonly Socket _socket;
    private readonly Action? _onDispose;
    private int _disposed; // Interlocked latch — a double Dispose must not run the owner callback twice

    /// <summary>Wraps a TCP client. Dispose closes the <see cref="TcpClient"/>.</summary>
    public StreamByteChannel(TcpClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _stream = client.GetStream();
        _socket = client.Client;
    }

    /// <summary>Extra cleanup hook invoked on Dispose (reclaims the listener's connection count — transport-package internal).</summary>
    internal StreamByteChannel(TcpClient client, Action onDispose)
        : this(client)
    {
        _onDispose = onDispose ?? throw new ArgumentNullException(nameof(onDispose));
    }

    /// <summary>
    /// Wraps an already-established stream (e.g. a TLS-authenticated <c>SslStream</c>).
    /// Dispose closes the stream, which also closes the underlying socket. <paramref name="socket"/>
    /// is the raw socket used for connection-state queries (<see cref="IsConnected"/>) and socket options.
    /// </summary>
    public StreamByteChannel(Stream stream, Socket socket)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _socket = socket ?? throw new ArgumentNullException(nameof(socket));
    }

    /// <summary>Extra cleanup hook invoked on Dispose (reclaims the listener's connection count — transport-package internal).</summary>
    internal StreamByteChannel(Stream stream, Socket socket, Action onDispose)
        : this(stream, socket)
    {
        _onDispose = onDispose ?? throw new ArgumentNullException(nameof(onDispose));
    }

    /// <summary>The raw socket, for applying socket options such as keep-alive.</summary>
    public Socket Socket => _socket;

    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && _socket.Connected;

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
            // TcpClient path: dispose the client (stream included). Stream path: dispose the stream, then the
            // socket — the TLS stream is created with leaveInnerStreamOpen (a failed handshake must keep the
            // connection for the TLS 1.2 retry, COM-SEC-001), so the socket no longer closes with it.
            if (_client != null)
            {
                _client.Dispose();
            }
            else
            {
                try
                {
                    _stream.Dispose();
                }
                finally
                {
                    _socket.Dispose();
                }
            }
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
