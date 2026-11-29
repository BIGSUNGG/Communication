using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Channels;

namespace Communication.IPC.Stream;

/// <summary>
/// Unix-domain-socket <see cref="IByteChannel"/>. The socket is a raw byte stream — framing stays
/// upstream in the pipeline, exactly like <see cref="NamedPipeByteChannel"/> and the TCP stream
/// channel.
/// </summary>
public sealed class UdsSocketByteChannel : IByteChannel
{
    private readonly Socket _socket;
    private readonly Action? _onDispose;
    private int _disposed;

    /// <summary>Wraps a connected unix-domain socket.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="socket"/> is <c>null</c>.</exception>
    public UdsSocketByteChannel(Socket socket)
        : this(socket, onDispose: null)
    {
    }

    internal UdsSocketByteChannel(Socket socket, Action? onDispose)
    {
        _socket = socket ?? throw new ArgumentNullException(nameof(socket));
        _onDispose = onDispose;
    }

    /// <summary>Peer identity of this connection; <c>false</c> where the platform does not expose it.</summary>
    public bool TryGetPeerCredentials(out UdsPeerCredentials credentials) =>
        UdsPeerCredentials.TryGet(_socket, out credentials);

    /// <summary>Connected and not disposed locally. A remote close is only observable through a read.</summary>
    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && _socket.Connected;

    /// <summary>Reads bytes; returns 0 for end of stream (remote close).</summary>
    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return 0;
        }

        try
        {
            return await _socket.ReceiveAsync(buffer, SocketFlags.None, cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return 0;
        }
        catch (SocketException e) when (IsClosed(e))
        {
            return 0;
        }
    }

    /// <summary>Writes the whole buffer; a peer that closed the connection raises <see cref="IOException"/>.</summary>
    public async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new IOException("The unix-domain socket is closed.");
        }

        // SendAsync may accept fewer bytes than offered on a stream socket — loop until drained.
        while (!buffer.IsEmpty)
        {
            int sent = await _socket.SendAsync(buffer, SocketFlags.None, cancellationToken).ConfigureAwait(false);
            if (sent <= 0)
            {
                throw new IOException("The unix-domain socket closed during a write.");
            }

            buffer = buffer.Slice(sent);
        }
    }

    /// <summary>Closes the socket. Disposing twice is a no-op; a pending read completes with 0.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _socket.Dispose();
        }
        finally
        {
            _onDispose?.Invoke();
        }
    }

    private static bool IsClosed(SocketException exception) =>
        exception.SocketErrorCode is
            SocketError.ConnectionReset or
            SocketError.ConnectionAborted or
            SocketError.Shutdown or
            SocketError.NotConnected or
            SocketError.OperationAborted;
}
