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
