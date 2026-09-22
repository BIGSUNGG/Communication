using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Channels;

namespace Communication.Shared.Framing;

/// <summary>
/// Reads length-prefix frames from an <see cref="IByteChannel"/>.
/// Partial reads accumulate into a single pooled buffer (ArrayPool); completed frames are
/// returned as zero-copy slices of that buffer. The buffer grows based only on data actually
/// accumulated, never on the declared frame length — defeating memory-amplification attacks
/// that pre-allocate huge buffers from a header alone.
/// </summary>
/// <remarks>
/// Compaction (pulling unprocessed data to the front of the buffer) runs **only when the
/// read window runs low, not once per frame** — compacting each of N frames arriving bundled
/// in one segment would degrade to O(N²) copying.
/// </remarks>
public sealed class LengthPrefixFrameReader : IDisposable
{
    private const int DefaultBufferSize = 64 * 1024;

    // Lower bound for the socket read window — when free space at the tail falls below this,
    // compact (and grow if still short).
    private const int MinReadWindow = 4096;

    private readonly IByteChannel _channel;
    private readonly TimeSpan? _frameTimeout;
    private readonly int _maxFrameLength;
    private byte[] _buffer;
    private int _offset; // index of the first unprocessed byte
    private int _end;    // one past the last accumulated byte
    private int _compactionCount;
    private bool _disposed;

    /// <param name="channel">The byte channel to read from.</param>
    /// <param name="frameTimeout">
    /// Deadline for completing a frame. Starts when the first byte of a frame arrives; if the
    /// frame is not complete within this time, throws <see cref="TimeoutException"/>.
    /// <c>null</c> or a non-positive value disables the deadline.
    /// </param>
    /// <param name="maxFrameLength">
    /// Maximum accepted frame length. Longer frames are rejected with
    /// <see cref="System.IO.InvalidDataException"/>. Defaults to the absolute cap
    /// (<see cref="LengthPrefixFramer.MaxFrameLength"/>) — the pipeline passes a lower value via options.
    /// </param>
    public LengthPrefixFrameReader(IByteChannel channel, TimeSpan? frameTimeout = null, int maxFrameLength = LengthPrefixFramer.MaxFrameLength)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _frameTimeout = frameTimeout is { } t && t > TimeSpan.Zero ? t : null;
        if (maxFrameLength <= 0 || maxFrameLength > LengthPrefixFramer.MaxFrameLength)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFrameLength));
        }

        _maxFrameLength = maxFrameLength;
        _buffer = ArrayPool<byte>.Shared.Rent(DefaultBufferSize);
    }

    /// <summary>
    /// Reads the payload of the next frame.
    /// </summary>
    /// <returns>
    /// A slice of the internal buffer — valid only until the next call (the buffer is reused).
    /// Empty memory = a clean end of stream at a frame boundary (remote close).
    /// </returns>
    /// <exception cref="EndOfStreamException">The stream ended in the middle of a frame.</exception>
    /// <exception cref="InvalidDataException">The frame length is zero, negative, or over the limit.</exception>
    /// <exception cref="TimeoutException">The frame deadline is enabled and the frame did not complete in time.</exception>
    public async ValueTask<ReadOnlyMemory<byte>> ReadFrameAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(LengthPrefixFrameReader));
        }

        CancellationTokenSource? deadlineCts = null;
        try
        {
            while (true)
            {
                int buffered = _end - _offset; // unprocessed (not yet consumed) bytes
                if (buffered >= LengthPrefixFramer.HeaderSize)
                {
                    int length = BinaryPrimitives.ReadInt32LittleEndian(_buffer.AsSpan(_offset, LengthPrefixFramer.HeaderSize));
                    if (length <= 0)
                    {
                        throw new InvalidDataException($"Invalid frame length: {length}");
                    }

                    if (length > _maxFrameLength)
                    {
                        throw new InvalidDataException($"Invalid frame length: {length} (limit {_maxFrameLength})");
                    }

                    int frameTotal = LengthPrefixFramer.HeaderSize + length;
                    if (buffered >= frameTotal)
                    {
                        // Whole frame already buffered — zero-copy slice.
                        _offset += frameTotal;
                        return new ReadOnlyMemory<byte>(_buffer, _offset - length, length);
                    }
                }

                // Secure the read window — compact when the tail is short, grow if compaction
                // still leaves the window short (buffer full of unprocessed data). Never
                // pre-allocates from the declared length (defense against slow amplification
                // attacks that send a header and trickle the body).
                if (_buffer.Length - _end < MinReadWindow)
                {
                    Compact();
                    if (_buffer.Length - _end < MinReadWindow)
                    {
                        EnsureCapacity(_buffer.Length + MinReadWindow);
                    }
                }

                // Frame deadline — armed once, starting when unprocessed bytes exist (a frame
                // is in flight). A fully idle connection with zero buffered bytes is not subject
                // to the deadline (keep-alive is the app's responsibility).
                CancellationToken readToken = cancellationToken;
                if (_frameTimeout.HasValue && _end - _offset > 0)
                {
                    if (deadlineCts is null)
                    {
                        deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        deadlineCts.CancelAfter(_frameTimeout.Value);
                    }

                    readToken = deadlineCts.Token;
                }

                int read;
                try
                {
                    read = await _channel.ReadAsync(_buffer.AsMemory(_end), readToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (deadlineCts is not null && deadlineCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException($"Frame did not complete within {_frameTimeout!.Value}.");
                }

                if (read <= 0)
                {
                    if (_end - _offset == 0)
                    {
                        return ReadOnlyMemory<byte>.Empty; // EOF at a frame boundary
                    }

                    throw new EndOfStreamException("The stream ended in the middle of a frame.");
                }

                _end += read;
            }
        }
        finally
        {
            deadlineCts?.Dispose();
        }
    }

    /// <summary>Pulls unprocessed data to the front of the buffer. Call only when the window is short — compacting every frame is O(N²) copying.</summary>
    private void Compact()
    {
        int remaining = _end - _offset;
        if (_offset > 0)
        {
            if (remaining > 0)
            {
                Buffer.BlockCopy(_buffer, _offset, _buffer, 0, remaining);
            }

            _compactionCount++;
            _offset = 0;
        }

        _end = remaining;
    }

    /// <summary>Grows the buffer (doubling, ArrayPool re-rent). Call only right after compaction (_offset == 0).</summary>
    private void EnsureCapacity(int required)
    {
        if (_buffer.Length >= required)
        {
            return;
        }

        int target = Math.Max(_buffer.Length * 2, required);
        byte[] bigger = ArrayPool<byte>.Shared.Rent(target);
        _buffer.AsSpan(0, _end).CopyTo(bigger);
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = bigger;
    }

    /// <summary>Test hook — current capacity of the accumulation buffer.</summary>
    internal int BufferCapacity => _buffer.Length;

    /// <summary>Test hook — number of compactions performed (detects regressions to per-frame compaction).</summary>
    internal int CompactionCount => _compactionCount;

    /// <summary>Disposes the reader. The accumulation buffer is left to the GC — see the note below.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        // Do not return the accumulation buffer to the pool: the receive loop may still be in
        // ReadAsync on it (cancellation does not abort in-flight I/O immediately), and returning
        // it could let another component write into the same array. Leave it to the GC.
        _buffer = Array.Empty<byte>();
    }
}
