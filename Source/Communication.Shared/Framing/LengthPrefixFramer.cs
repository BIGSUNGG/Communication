using System;
using System.Buffers;
using System.Buffers.Binary;

namespace Communication.Shared.Framing;

/// <summary>
/// Write side of 4-byte little-endian length + payload framing.
/// For the read side (partial-read handling), see <see cref="LengthPrefixFrameReader"/>.
/// </summary>
public static class LengthPrefixFramer
{
    /// <summary>Header (length field) size.</summary>
    public const int HeaderSize = 4;

    /// <summary>
    /// Absolute cap on frame length. The pipeline's effective cap is
    /// <c>MessageQueueOptions.MaxFrameLength</c> (default 4MB), lowered below this; values
    /// above this absolute cap are never allowed.
    /// </summary>
    public const int MaxFrameLength = 64 * 1024 * 1024;

    /// <summary>
    /// High bit of the length field: the payload is Brotli-compressed. Valid lengths are at most
    /// <see cref="MaxFrameLength"/>, so this bit is never set on an uncompressed frame — a peer that leaves
    /// compression off sees the exact same bytes as before it existed.
    /// </summary>
    public const int CompressedFlag = unchecked((int)0x8000_0000);

    /// <summary>
    /// Second-high bit of the length field: the payload is a stream frame
    /// (<c>Communication.Shared.Streaming.StreamFrame</c>) belonging to the stream channel. Also never set
    /// by a plain length, so a peer that never enables streaming reads no different bytes, and a peer that
    /// does not understand streams rejects the frame as over-limit (fail closed) instead of misparsing it.
    /// </summary>
    public const int StreamFlag = 0x4000_0000;

    /// <summary>
    /// Bit mask of every flag the length field carries; the remaining bits are the payload length.
    /// </summary>
    public const int FlagMask = CompressedFlag | StreamFlag;

    /// <summary>Writes a length prefix + payload into <paramref name="destination"/>.</summary>
    public static void WriteFrame(IBufferWriter<byte> destination, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxFrameLength)
        {
            throw new ArgumentException($"Frame length {payload.Length} exceeds the limit of {MaxFrameLength}.", nameof(payload));
        }

        Span<byte> header = stackalloc byte[HeaderSize];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        destination.Write(header);
        destination.Write(payload);
    }
}
