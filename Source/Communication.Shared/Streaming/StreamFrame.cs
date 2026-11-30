using System;
using System.Buffers.Binary;
using System.Text;

namespace Communication.Shared.Streaming;

/// <summary>Frame kinds carried inside a length-prefixed stream frame.</summary>
internal enum StreamFrameOp : byte
{
    Open = 1,
    Data = 2,
    Complete = 3,
    Reset = 4,
    Window = 5,
}

/// <summary>
/// Wire layout of a stream frame's payload (the length prefix marks the frame as a stream frame):
/// <code>
/// [0]     op
/// [1]     flags: bit0 set = the frame sender opened this stream
/// [2..5]  int32 stream id
/// [6..9]  int32 argument (op specific)
/// [10..]  body (route for Open, data for Data)
/// </code>
/// The opener flag is what keeps the two directions of one connection's id space apart: a side may use an
/// id for a stream it opened while the peer uses the same number for its own — the flag, not the id,
/// decides which dictionary a frame addresses. Neither side needs to know if it is "client" or "server".
/// </summary>
internal static class StreamFrame
{
    internal const int HeaderSize = 10;
    internal const byte OpenerFlag = 0x01;

    /// <summary>Header plus the largest body the frame may carry for a given frame limit.</summary>
    internal static int MaxBodyBytes => Communication.Shared.Framing.LengthPrefixFramer.MaxFrameLength - HeaderSize;

    internal static int Write(
        Span<byte> destination,
        StreamFrameOp op,
        bool opener,
        int streamId,
        int argument,
        ReadOnlySpan<byte> body)
    {
        destination[0] = (byte)op;
        destination[1] = opener ? OpenerFlag : (byte)0;
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(2), streamId);
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(6), argument);
        body.CopyTo(destination.Slice(HeaderSize));
        return HeaderSize + body.Length;
    }

    internal static int ReadStreamId(ReadOnlySpan<byte> frame) => BinaryPrimitives.ReadInt32LittleEndian(frame.Slice(2));

    internal static int ReadArgument(ReadOnlySpan<byte> frame) => BinaryPrimitives.ReadInt32LittleEndian(frame.Slice(6));

    internal static bool ReadOpener(ReadOnlySpan<byte> frame) => (frame[1] & OpenerFlag) != 0;

    internal static ReadOnlySpan<byte> ReadBody(ReadOnlySpan<byte> frame) => frame.Slice(HeaderSize);

    internal static string DecodeRoute(ReadOnlySpan<byte> body) => Encoding.UTF8.GetString(body.ToArray());

    internal static byte[] EncodeRoute(string route) => Encoding.UTF8.GetBytes(route);
}
