using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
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
/// that pre-allocate huge buffers from a header alone. After a large frame has been consumed the
/// buffer shrinks back to the configured initial size, so one oversized frame does not pin the
/// grown buffer for the lifetime of the connection (R20), and the rented array is returned to the
/// pool on dispose instead of being left to the GC (R10).
/// </summary>
/// <remarks>
/// Compaction (pulling unprocessed data to the front of the buffer) runs **only when the
/// read window runs low, not once per frame** — compacting each of N frames arriving bundled
/// in one segment would degrade to O(N²) copying.
/// </remarks>
public sealed class LengthPrefixFrameReader : IDisposable
{
    /// <summary>
    /// Fallback initial accumulation-buffer size. Kept for compatibility; the per-connection size
    /// now comes from the owning pipeline (<c>MessageQueueOptions.InitialReceiveBufferSize</c>,
    /// passed to the constructor), so this is a default value, not a hard-wired size.
    /// </summary>
    public const int DefaultBufferSize = 64 * 1024;

    // Lower bound for the socket read window — when free space at the tail falls below this,
    // compact (and grow if still short).
    private const int MinReadWindow = 4096;

    private readonly IByteChannel _channel;
    private readonly TimeSpan? _frameTimeout;
    private readonly TimeSpan? _idleTimeout;
    private readonly int _maxFrameLength;
    private readonly int _initialBufferSize;
    private byte[] _buffer;

    // Previous generation's array. Callers hold zero-copy slices of the buffer we just replaced, so
    // a replaced array is retired for one generation and only returned to the pool at the start of
    // the next read (when those slices have expired by contract).
    private byte[]? _retiredBuffer;

    private int _offset; // index of the first unprocessed byte
    private int _end;    // one past the last accumulated byte
    private int _compactionCount;
    private int _framesSinceGrowth; // hysteresis: a single large frame must not trigger a shrink→grow cycle (REG-3)
    private int _returnedBufferCount;      // test hook — pooled arrays handed back (exactly-once pin)
    private int _rented;                   // 1 while _buffer is a pooled array that must go back exactly once
    private int _released;                 // 1 once the owned resources were handed back (Dispose or the owning in-flight read)
    private const int ShrinkHysteresisFrames = 8;
    private int _readsInFlight;

    /// <summary>
    /// Whether the frame returned by the last <see cref="ReadFrameAsync"/> carried the compression bit in
    /// its length prefix. Read it immediately after the call — the next read overwrites it.
    /// </summary>
    public bool LastFrameCompressed { get; private set; }

    /// <summary>
    /// Whether the frame returned by the last <see cref="ReadFrameAsync"/> is a stream frame
    /// (<see cref="LengthPrefixFramer.StreamFlag"/>). Read it immediately after the call — the next read
    /// overwrites it. A pipeline without the stream channel enabled rejects such a frame instead of
    /// handing its bytes to the message converter.
    /// </summary>
    public bool LastFrameIsStream { get; private set; }
    private int _disposed;

    // One CancellationTokenSource per reader, reused across frames (R30) instead of a linked source
    // plus a CancelAfter timer per read. The frame deadline is a Stopwatch timestamp so expiry is
    // judged deterministically even when data keeps arriving.
    private CancellationTokenSource? _deadlineSource;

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
    /// <param name="initialReceiveBufferSize">
    /// Initial accumulation-buffer size. The buffer grows as frames arrive and shrinks back to this
    /// size after a large frame is consumed. Defaults to <see cref="DefaultBufferSize"/>; the
    /// pipeline passes <c>MessageQueueOptions.InitialReceiveBufferSize</c>.
    /// </param>
    /// <param name="idleTimeout">
    /// Absolute silence deadline: when no bytes at all arrive for this long, throws
    /// <see cref="TimeoutException"/>. This is the complement of <paramref name="frameTimeout"/>
    /// (which only measures a frame already in progress). <c>null</c> or a non-positive value disables it.
    /// </param>
    public LengthPrefixFrameReader(IByteChannel channel, TimeSpan? frameTimeout = null, int maxFrameLength = LengthPrefixFramer.MaxFrameLength, int initialReceiveBufferSize = DefaultBufferSize, TimeSpan? idleTimeout = null)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _frameTimeout = frameTimeout is { } t && t > TimeSpan.Zero ? t : null;
        _idleTimeout = idleTimeout is { } i && i > TimeSpan.Zero ? i : null;
        if (maxFrameLength <= 0 || maxFrameLength > LengthPrefixFramer.MaxFrameLength)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFrameLength));
        }

        // Deliberately not coupled to maxFrameLength: one buffer may hold several frames, so a
        // large frame cap with a small initial buffer is a valid, memory-friendly combination.
        // (The options setter validates the pairing for the pipeline path.)
        if (initialReceiveBufferSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(initialReceiveBufferSize));
        }

        _maxFrameLength = maxFrameLength;
        _initialBufferSize = initialReceiveBufferSize;
        _buffer = ArrayPool<byte>.Shared.Rent(initialReceiveBufferSize);
        _rented = 1;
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
        Interlocked.Increment(ref _readsInFlight);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(LengthPrefixFrameReader));
            }

            // The previous frame's slice expires when a new read starts — hand its array back now.
            ReleaseRetiredBuffer();

            bool deadlineArmed = false;
            TimeSpan? armedLimit = null;
            long frameStartedAt = 0;
            CancellationTokenRegistration callerRegistration = default;
            try
            {
                while (true)
                {
                    int buffered = _end - _offset; // unprocessed (not yet consumed) bytes
                    if (buffered >= LengthPrefixFramer.HeaderSize)
                    {
                        int header = BinaryPrimitives.ReadInt32LittleEndian(_buffer.AsSpan(_offset, LengthPrefixFramer.HeaderSize));
                        LastFrameCompressed = (header & LengthPrefixFramer.CompressedFlag) != 0;
                        LastFrameIsStream = (header & LengthPrefixFramer.StreamFlag) != 0;
                        if (LastFrameCompressed && LastFrameIsStream)
                        {
                            // The two flags describe mutually exclusive payloads; a frame claiming both is
                            // ambiguous and must not be guessed at.
                            throw new InvalidDataException("A frame cannot be both compressed and a stream frame.");
                        }

                        int length = header & ~LengthPrefixFramer.FlagMask;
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
                            ReadOnlyMemory<byte> frame = new(_buffer, _offset - length, length);
                            _framesSinceGrowth++;
                            ShrinkBufferIfIdle(); // grow back down once the large frame is consumed
                            return frame;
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

                    // Two deadlines, one timer. A frame already in progress is bounded by
                    // FrameTimeout (slowloris); a connection that sends nothing at all is bounded by
                    // IdleTimeout (silent slot hoarding). Switching between them (bytes arrived, then
                    // stopped) re-arms from the moment the state changed.
                    TimeSpan? deadline = _end - _offset > 0 ? _frameTimeout : _idleTimeout;
                    CancellationToken readToken = cancellationToken;
                    if (deadline.HasValue)
                    {
                        if (!deadlineArmed || armedLimit != deadline)
                        {
                            callerRegistration.Dispose();
                            deadlineArmed = true;
                            armedLimit = deadline;
                            (frameStartedAt, callerRegistration) = ArmDeadline(cancellationToken, deadline.Value);
                        }
                        else if (ElapsedSince(frameStartedAt) >= deadline.Value)
                        {
                            throw DeadlineException(deadline.Value);
                        }

                        readToken = _deadlineSource!.Token;
                    }

                    int read;
                    try
                    {
                        read = await _channel.ReadAsync(_buffer.AsMemory(_end), readToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (deadlineArmed && _deadlineSource is { IsCancellationRequested: true } && !cancellationToken.IsCancellationRequested)
                    {
                        throw DeadlineException(armedLimit ?? _frameTimeout ?? _idleTimeout ?? TimeSpan.Zero);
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
                callerRegistration.Dispose();
            }
        }
        finally
        {
            if (Interlocked.Decrement(ref _readsInFlight) == 0 && Volatile.Read(ref _disposed) != 0)
            {
                // Dispose deferred the release to us — the channel may still write into the array
                // until this read unwinds, so the owning read is the one that hands it back.
                ReleaseOwnedResources();
            }
        }
    }

    /// <summary>
    /// Arms the reused timeout source for this frame and returns the frame's start timestamp / any
    /// caller-cancellation registration. Caller cancellation is forwarded through a registration
    /// rather than a linked source, so no extra source is allocated per frame.
    /// </summary>
    private (long StartedAt, CancellationTokenRegistration CallerRegistration) ArmDeadline(CancellationToken cancellationToken, TimeSpan limit)
    {
        CancellationTokenSource source = _deadlineSource ??= new CancellationTokenSource();
        if (source.IsCancellationRequested)
        {
            // A previous frame left the source canceled (timeout or caller cancel). netstandard2.1
            // has no TryReset, so recreating is the only way to get a clean source back.
            source.Dispose();
            source = _deadlineSource = new CancellationTokenSource();
        }

        long startedAt = Stopwatch.GetTimestamp();
        source.CancelAfter(limit); // one timer per frame, replaced on the next arm
        CancellationTokenRegistration registration = default;
        if (cancellationToken.CanBeCanceled)
        {
            registration = cancellationToken.Register(static state => CancelQuietly((CancellationTokenSource)state!), source);
        }

        return (startedAt, registration);
    }

    private static void CancelQuietly(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The reader was disposed while the caller token fired — nothing left to cancel.
        }
    }

    private static TimeoutException DeadlineException(TimeSpan limit)
        => new($"The connection deadline of {limit} elapsed (frame or idle timeout).");

    /// <summary>Time elapsed since a <see cref="Stopwatch"/> timestamp (<c>Stopwatch.GetElapsedTime</c> is not in netstandard2.1).</summary>
    private static TimeSpan ElapsedSince(long startedAt)
        => TimeSpan.FromSeconds((double)(Stopwatch.GetTimestamp() - startedAt) / Stopwatch.Frequency);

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
        byte[] previous = _buffer;
        _buffer = bigger;
        _framesSinceGrowth = 0; // a growth restarts the shrink hysteresis window
        RetireOrReturn(previous);
    }

    /// <summary>
    /// Drops back to the initial buffer size once a large frame has been fully consumed (R20).
    /// Never shrinks while unprocessed bytes remain, and the replaced array is only retired — a
    /// caller still holds a zero-copy slice of it, so it goes back to the pool one read later.
    /// </summary>
    private void ShrinkBufferIfIdle()
    {
        if (_end != _offset)
        {
            return; // pending bytes — a shrink would have to copy and cannot happen mid-stream
        }

        if ((long)_buffer.Length <= (long)_initialBufferSize * 4)
        {
            return;
        }

        // Hysteresis: hold the larger buffer for a few frames. Shrinking on the first small frame
        // made every >initial*4 frame re-grow (rent + copy) on the next one (REG-3).
        if (_framesSinceGrowth < ShrinkHysteresisFrames)
        {
            return;
        }

        _framesSinceGrowth = 0;

        byte[] smaller = ArrayPool<byte>.Shared.Rent(_initialBufferSize);
        byte[] previous = _buffer;
        _buffer = smaller;
        _offset = 0;
        _end = 0;
        RetireOrReturn(previous);
    }

    /// <summary>Retires the array we just stopped using; the previous generation's array is safe to return (no caller can still reach it).</summary>
    private void RetireOrReturn(byte[] released)
    {
        byte[]? retired = _retiredBuffer;
        _retiredBuffer = released;
        if (retired is not null)
        {
            Interlocked.Increment(ref _returnedBufferCount);
            ArrayPool<byte>.Shared.Return(retired);
        }
    }

    /// <summary>Hands the retired generation back to the pool — called when its slices have expired (next read, or dispose).</summary>
    private void ReleaseRetiredBuffer()
    {
        byte[]? retired = _retiredBuffer;
        if (retired is null)
        {
            return;
        }

        _retiredBuffer = null;
        Interlocked.Increment(ref _returnedBufferCount);
        ArrayPool<byte>.Shared.Return(retired);
    }

    /// <summary>Test hook — current capacity of the accumulation buffer.</summary>
    internal int BufferCapacity => _buffer.Length;

    /// <summary>Test hook — number of compactions performed (detects regressions to per-frame compaction).</summary>
    internal int CompactionCount => _compactionCount;

    /// <summary>Test hook — number of pooled arrays handed back to the <c>ArrayPool</c> (exactly-once pin).</summary>
    internal int ReturnedBufferCount => Volatile.Read(ref _returnedBufferCount);

    /// <summary>
    /// Disposes the reader and returns the rented buffer to the pool (R10).
    /// Invariant: the current array goes back **exactly once** — either here, or by the read that is
    /// still in flight on it (the channel may keep writing into the array until that read unwinds).
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return; // double dispose — the buffer was already handed back exactly once
        }

        if (Volatile.Read(ref _readsInFlight) == 0)
        {
            ReleaseOwnedResources();
        }
    }

    private void ReleaseOwnedResources()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0)
        {
            return; // already released by the other owner (Dispose or the in-flight read)
        }

        ReleaseRetiredBuffer();

        // `_rented` is cleared exactly once, so the array is returned to the pool at most one time.
        if (Interlocked.Exchange(ref _rented, 0) != 0)
        {
            byte[] current = _buffer;
            _buffer = Array.Empty<byte>();
            Interlocked.Increment(ref _returnedBufferCount);
            ArrayPool<byte>.Shared.Return(current);
        }

        _deadlineSource?.Dispose();
        _deadlineSource = null;
    }
}
