using System.Buffers.Binary;
using System.IO;
using Communication.Shared.Framing;
using Communication.Shared.Messages;
using Xunit;

namespace Communication.Tests;

public class FramingTests
{
    private static void FeedFrame(FakeByteChannel channel, ReadOnlySpan<byte> payload)
    {
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        channel.Feed(header);
        channel.Feed(payload);
    }

    [Fact]
    public async Task FrameRoundTrip_WithOneByteReads()
    {
        var channel = new FakeByteChannel();
        byte[] payload = "hello"u8.ToArray();
        FeedFrame(channel, payload);

        using var reader = new LengthPrefixFrameReader(channel);
        ReadOnlyMemory<byte> frame = await reader.ReadFrameAsync();
        Assert.Equal(payload, frame.ToArray());
    }

    [Fact]
    public async Task TwoFramesInBuffer_SlicedConsecutively()
    {
        var channel = new FakeByteChannel();
        FeedFrame(channel, "one"u8);
        FeedFrame(channel, "two"u8);
        channel.Complete();

        using var reader = new LengthPrefixFrameReader(channel);
        Assert.Equal("one"u8.ToArray(), (await reader.ReadFrameAsync()).ToArray());
        Assert.Equal("two"u8.ToArray(), (await reader.ReadFrameAsync()).ToArray());
        Assert.True((await reader.ReadFrameAsync()).IsEmpty); // EOF at a frame boundary
    }

    [Fact]
    public async Task FrameLargerThanBuffer_GrowsAndRoundTrips()
    {
        var channel = new FakeByteChannel();
        byte[] payload = new byte[64 * 1024 + 100]; // over the default buffer (64KB) → the growth path
        new Random(42).NextBytes(payload);
        FeedFrame(channel, payload);

        using var reader = new LengthPrefixFrameReader(channel);
        ReadOnlyMemory<byte> frame = await reader.ReadFrameAsync();
        Assert.Equal(payload, frame.ToArray());
    }

    [Fact]
    public async Task ReadFrame_AtCleanEof_ReturnsEmpty()
    {
        var channel = new FakeByteChannel();
        channel.Complete();

        using var reader = new LengthPrefixFrameReader(channel);
        Assert.True((await reader.ReadFrameAsync()).IsEmpty);
    }

    [Fact]
    public async Task EofMidHeader_Throws()
    {
        var channel = new FakeByteChannel();
        channel.Feed(new byte[] { 0x01, 0x00 }); // EOF mid-header
        channel.Complete();

        using var reader = new LengthPrefixFrameReader(channel);
        await Assert.ThrowsAsync<EndOfStreamException>(() => reader.ReadFrameAsync().AsTask());
    }

    [Fact]
    public async Task EofMidBody_Throws()
    {
        var channel = new FakeByteChannel();
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, 10);
        channel.Feed(header);
        channel.Feed(new byte[] { 0x01, 0x02 }); // EOF mid-body
        channel.Complete();

        using var reader = new LengthPrefixFrameReader(channel);
        await Assert.ThrowsAsync<EndOfStreamException>(() => reader.ReadFrameAsync().AsTask());
    }

    [Fact]
    public async Task ZeroLengthFrame_Throws()
    {
        var channel = new FakeByteChannel();
        channel.Feed(new byte[] { 0x00, 0x00, 0x00, 0x00 });

        using var reader = new LengthPrefixFrameReader(channel);
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadFrameAsync().AsTask());
    }

    [Fact]
    public async Task NegativeLength_Throws()
    {
        var channel = new FakeByteChannel();
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, -1);
        channel.Feed(header);

        using var reader = new LengthPrefixFrameReader(channel);
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadFrameAsync().AsTask());
    }

    [Fact]
    public async Task OverLimitLength_Throws()
    {
        var channel = new FakeByteChannel();
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, LengthPrefixFramer.MaxFrameLength + 1);
        channel.Feed(header);

        using var reader = new LengthPrefixFrameReader(channel);
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadFrameAsync().AsTask());
    }

    [Fact]
    public async Task LargeDeclaredFrame_PartialArrival_BufferStaysNearAccumulated()
    {
        // Amplification-attack scenario: send only a 64MB declared-length header and barely
        // trickle the body. The buffer must grow based on accumulated data, never the declared
        // length.
        var channel = new FakeByteChannel();
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, LengthPrefixFramer.MaxFrameLength); // 64MB
        channel.Feed(header);
        channel.Feed(new byte[] { 0x01, 0x02, 0x03, 0x04 }); // only 4 bytes of the body arrive

        using var reader = new LengthPrefixFrameReader(channel);
        ValueTask<ReadOnlyMemory<byte>> pending = reader.ReadFrameAsync();

        // Frame incomplete — the read should still be waiting.
        await Task.Delay(50);
        Assert.False(pending.IsCompleted);
        Assert.True(
            reader.BufferCapacity < 1024 * 1024,
            $"Buffer is {reader.BufferCapacity} bytes — suspicious of declared-length pre-allocation");

        // Release via stream end — an incomplete frame means EndOfStream.
        channel.Complete();
        await Assert.ThrowsAsync<EndOfStreamException>(() => pending.AsTask());
    }

    [Fact]
    public async Task LargeFrame_IncrementalGrowth_StillRoundTrips()
    {
        // Even after the switch to accumulated-size growth, a frame many times larger than
        // the default buffer (64KB) must reassemble correctly through the growth path.
        var channel = new FakeByteChannel();
        byte[] payload = new byte[512 * 1024];
        new Random(7).NextBytes(payload);
        FeedFrame(channel, payload);

        using var reader = new LengthPrefixFrameReader(channel);
        ReadOnlyMemory<byte> frame = await reader.ReadFrameAsync();
        Assert.Equal(payload, frame.ToArray());
        Assert.True(reader.BufferCapacity <= 2 * (payload.Length + 4), "Exceeded the accumulated-size growth cap (2x)");
    }

    /// <summary>
    /// R20 pin: one oversized frame must not pin the grown buffer for the lifetime of the
    /// connection. After the large frame is consumed the buffer drops back to the configured
    /// initial size, and the next frame still reassembles correctly on the smaller buffer.
    /// </summary>
    [Fact]
    public async Task LargeFrame_ShrinksBufferAfterConsumption()
    {
        const int initial = 4096; // >= the reader's minimum read window, so the shrunken buffer is stable
        var channel = new FakeByteChannel();
        byte[] payload = new byte[initial * 16]; // well over initial * 8 — forces the growth path
        new Random(17).NextBytes(payload);
        FeedFrame(channel, payload);
        FeedFrame(channel, "after-shrink"u8);

        using var reader = new LengthPrefixFrameReader(channel, frameTimeout: null, initialReceiveBufferSize: initial);

        ReadOnlyMemory<byte> large = await reader.ReadFrameAsync();
        Assert.Equal(payload, large.ToArray());

        // The next frame must still arrive intact — a shrink that loses or duplicates bytes would
        // fail right here.
        Assert.Equal("after-shrink"u8.ToArray(), (await reader.ReadFrameAsync()).ToArray());

        // Shrink is deliberately not immediate: one large frame must not start a shrink→grow thrash
        // on the next frame (round-2 REG-3). The buffer is held for a few frames, then reclaimed.
        for (int i = 0; i < 16; i++)
        {
            FeedFrame(channel, "small"u8);
        }

        for (int i = 0; i < 16; i++)
        {
            Assert.Equal("small"u8.ToArray(), (await reader.ReadFrameAsync()).ToArray());
        }

        Assert.True(
            reader.BufferCapacity <= initial * 4,
            $"Buffer is {reader.BufferCapacity} bytes — it did not shrink back after the hysteresis window");
        Assert.True(reader.ReturnedBufferCount >= 1, "The replaced buffer was never returned to the pool");
    }

    /// <summary>R10 pin: the rented accumulation buffer is returned to the pool on dispose — exactly once, even on a double dispose.</summary>
    [Fact]
    public void Dispose_ReturnsRentedBuffer()
    {
        var channel = new FakeByteChannel();
        var reader = new LengthPrefixFrameReader(channel, frameTimeout: TimeSpan.FromSeconds(1));

        Assert.True(reader.BufferCapacity > 0, "The reader should start with a rented buffer");

        reader.Dispose();
        reader.Dispose(); // double dispose must not throw and must not return the same array twice

        Assert.Equal(0, reader.BufferCapacity); // the rented array is gone — the reader keeps no pooled memory
        Assert.Equal(1, reader.ReturnedBufferCount); // handed back exactly once
    }

    [Fact]
    public async Task PartialFrame_ExceedingFrameTimeout_ThrowsTimeout()
    {
        // Slowloris scenario: send the header plus a partial body, then stall.
        var channel = new FakeByteChannel();
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, 100);
        channel.Feed(header);
        channel.Feed(new byte[] { 0x01, 0x02, 0x03, 0x04 });

        using var reader = new LengthPrefixFrameReader(channel, frameTimeout: TimeSpan.FromMilliseconds(150));
        await Assert.ThrowsAsync<TimeoutException>(() => reader.ReadFrameAsync().AsTask());
    }

    [Fact]
    public async Task IdleConnection_IsNotSubjectToFrameTimeout()
    {
        // A fully idle connection with no bytes at all is not subject to the deadline — a
        // frame arriving later than the timeout still completes.
        var channel = new FakeByteChannel();
        using var reader = new LengthPrefixFrameReader(channel, frameTimeout: TimeSpan.FromMilliseconds(150));

        Task<ReadOnlyMemory<byte>> pending = reader.ReadFrameAsync().AsTask();
        await Task.Delay(300); // idle past the deadline — must not be dropped yet.
        Assert.False(pending.IsCompleted);

        FeedFrame(channel, "hi"u8.ToArray());
        ReadOnlyMemory<byte> frame = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("hi"u8.ToArray(), frame.ToArray());
    }

    [Fact]
    public async Task IdleTimeout_SilentConnection_ThrowsTimeout()
    {
        // The idle deadline reaps a connection that never sends a byte — the counterpart of
        // FrameTimeout, which only measures a frame already in progress.
        var channel = new FakeByteChannel();
        using var reader = new LengthPrefixFrameReader(
            channel,
            frameTimeout: TimeSpan.FromSeconds(30),
            idleTimeout: TimeSpan.FromMilliseconds(150));

        await Assert.ThrowsAsync<TimeoutException>(() => reader.ReadFrameAsync().AsTask());
    }

    [Fact]
    public async Task IdleTimeout_PartialFrame_KeepsTheFrameDeadline()
    {
        // Once a frame is in progress the strict idle deadline must step aside; otherwise a
        // legitimately slow sender inside its frame budget is dropped by the wrong deadline.
        var channel = new FakeByteChannel();
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, 5);
        channel.Feed(header);
        channel.Feed(new byte[] { (byte)'h' });

        using var reader = new LengthPrefixFrameReader(
            channel,
            frameTimeout: TimeSpan.FromSeconds(30),
            idleTimeout: TimeSpan.FromMilliseconds(150));
        Task<ReadOnlyMemory<byte>> pending = reader.ReadFrameAsync().AsTask();

        await Task.Delay(400); // well past the idle deadline
        Assert.False(pending.IsCompleted);

        channel.Feed("ello"u8.ToArray());
        ReadOnlyMemory<byte> frame = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("hello"u8.ToArray(), frame.ToArray());
    }

    [Fact]
    public async Task FrameTimeoutDisabled_PartialFrame_EndsOnlyOnStreamClose()
    {
        // Disabled (null) — a partial frame is held indefinitely; ending happens only via stream close.
        var channel = new FakeByteChannel();
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, 10);
        channel.Feed(header);
        channel.Feed(new byte[] { 0x01, 0x02 });

        using var reader = new LengthPrefixFrameReader(channel, frameTimeout: null);
        Task<ReadOnlyMemory<byte>> pending = reader.ReadFrameAsync().AsTask();
        await Task.Delay(250);
        Assert.False(pending.IsCompleted);

        channel.Complete();
        await Assert.ThrowsAsync<EndOfStreamException>(() => pending);
    }

    [Fact]
    public async Task CustomMaxFrameLength_OverLimitFrame_IsRejected()
    {
        // Frames over the custom cap are rejected immediately.
        var channel = new FakeByteChannel();
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, 1025);
        channel.Feed(header);

        using var reader = new LengthPrefixFrameReader(channel, frameTimeout: null, maxFrameLength: 1024);
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadFrameAsync().AsTask());
    }

    [Fact]
    public async Task CustomMaxFrameLength_AtLimitFrame_RoundTrips()
    {
        // A frame exactly at the cap passes normally.
        var channel = new FakeByteChannel();
        byte[] payload = new byte[1024];
        new Random(3).NextBytes(payload);
        FeedFrame(channel, payload);

        using var reader = new LengthPrefixFrameReader(channel, frameTimeout: null, maxFrameLength: 1024);
        ReadOnlyMemory<byte> frame = await reader.ReadFrameAsync();
        Assert.Equal(payload, frame.ToArray());
    }

    [Fact]
    public void MaxFrameLength_DefaultIs4MB_AndRejectsOutOfRange()
    {
        // With no options, the default cap (4MB) applies.
        var options = new MessageQueueOptions();
        Assert.Equal(4 * 1024 * 1024, options.MaxFrameLength);
        Assert.Throws<ArgumentOutOfRangeException>(() => { options.MaxFrameLength = 0; });
        Assert.Throws<ArgumentOutOfRangeException>(() => { options.MaxFrameLength = LengthPrefixFramer.MaxFrameLength + 1; });
    }

    [Fact]
    public void InitialReceiveBufferSize_DefaultIs16KB_AndRejectsOutOfRange()
    {
        var options = new MessageQueueOptions();
        Assert.Equal(16 * 1024, options.InitialReceiveBufferSize);
        Assert.Throws<ArgumentOutOfRangeException>(() => { options.InitialReceiveBufferSize = 0; });
        Assert.Throws<ArgumentOutOfRangeException>(() => { options.InitialReceiveBufferSize = options.MaxFrameLength + 1; });
    }

    [Fact]
    public void WriteFrame_ProducesLittleEndianLengthPrefix()
    {
        var writer = new System.Buffers.ArrayBufferWriter<byte>();
        byte[] payload = "abc"u8.ToArray();

        LengthPrefixFramer.WriteFrame(writer, payload);

        Assert.Equal(4 + payload.Length, writer.WrittenCount);
        Assert.Equal(payload.Length, BinaryPrimitives.ReadInt32LittleEndian(writer.WrittenSpan));
        Assert.Equal(payload, writer.WrittenSpan.Slice(4).ToArray());
    }

    [Fact]
    public void WriteFrame_OverLimit_Throws()
    {
        var writer = new System.Buffers.ArrayBufferWriter<byte>();
        byte[] rented = System.Buffers.ArrayPool<byte>.Shared.Rent(LengthPrefixFramer.MaxFrameLength + 1);
        try
        {
            Assert.Throws<ArgumentException>(
                () => LengthPrefixFramer.WriteFrame(writer, rented.AsSpan(0, LengthPrefixFramer.MaxFrameLength + 1)));
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Consumes N frames that arrived at once (pipelined) without compacting per frame —
    /// unconditional per-frame compaction would be O(N²) copying per segment (performance
    /// regression detection pin).
    /// </summary>
    [Fact]
    public async Task PipelinedFrames_DoNotCompactPerFrame()
    {
        var channel = new FakeByteChannel();
        const int frameCount = 50;
        byte[] payload = new byte[100];
        new Random(7).NextBytes(payload);
        for (int i = 0; i < frameCount; i++)
        {
            FeedFrame(channel, payload);
        }

        channel.Complete();

        using var reader = new LengthPrefixFrameReader(channel);
        for (int i = 0; i < frameCount; i++)
        {
            ReadOnlyMemory<byte> frame = await reader.ReadFrameAsync();
            Assert.Equal(payload, frame.ToArray());
        }

        Assert.True((await reader.ReadFrameAsync()).IsEmpty); // all consumed — EOF at a frame boundary
        Assert.InRange(reader.CompactionCount, 0, 1); // compacts only when the window runs short — 49 times if done per frame
    }
}
