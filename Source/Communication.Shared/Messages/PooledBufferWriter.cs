using System;
using System.Buffers;

namespace Communication.Shared.Messages;

/// <summary>
/// ArrayPool-backed growable <see cref="IBufferWriter{T}"/> for pipeline serialization and coalesced batches.
/// </summary>
internal sealed class PooledBufferWriter : IBufferWriter<byte>, IDisposable
{
    // Cap on retaining a buffer grown by one large batch (256KB) — Clear re-rents at the initial size above this.
    private const int MaxRetainedBytes = 256 * 1024;

    private readonly int _initialCapacity;
    private byte[] _buffer;
    private int _written;

    public PooledBufferWriter(int initialCapacity = 4096)
    {
        _initialCapacity = Math.Max(initialCapacity, 16);
        _buffer = ArrayPool<byte>.Shared.Rent(_initialCapacity);
    }

    /// <summary>The region written so far.</summary>
    public ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, _written);

    /// <summary>The region written so far, as a span.</summary>
    public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _written);

    /// <summary>Exposes the written region for in-place rewrites (e.g. filling in the length header). Pipeline-internal only.</summary>
    public Span<byte> GetWritableSpan() => _buffer.AsSpan(0, _written);

    public int WrittenCount => _written;

    /// <summary>Rolls the write position back (discards a partially serialized frame).</summary>
    public void RewindTo(int count)
    {
        if (count < 0 || count > _written)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        _written = count;
    }

    public void Clear()
    {
        _written = 0;

        if (_buffer.Length > MaxRetainedBytes)
        {
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = ArrayPool<byte>.Shared.Rent(_initialCapacity);
        }
    }

    public void Advance(int count)
    {
        if (count < 0 || _written + count > _buffer.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        _written += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _buffer.AsMemory(_written);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        EnsureCapacity(sizeHint);
        return _buffer.AsSpan(_written);
    }

    private void EnsureCapacity(int sizeHint)
    {
        if (sizeHint < 1)
        {
            sizeHint = 1;
        }

        if (_written + sizeHint <= _buffer.Length)
        {
            return;
        }

        int target = Math.Max(_buffer.Length * 2, _written + sizeHint);
        byte[] bigger = ArrayPool<byte>.Shared.Rent(target);
        _buffer.AsSpan(0, _written).CopyTo(bigger);
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = bigger;
    }

    public void Dispose()
    {
        byte[] buffer = _buffer;
        _buffer = Array.Empty<byte>();
        _written = 0;
        if (buffer.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
