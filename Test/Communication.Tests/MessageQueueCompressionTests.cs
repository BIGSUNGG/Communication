using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Communication.Shared.Channels;
using Communication.Shared.Connection;
using Communication.Shared.Framing;
using Communication.Shared.Messages;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// Payload compression (<see cref="MessageQueueOptions.CompressionEnabled"/>): off by default with
/// byte-identical frames, threshold-aware, self-describing on the wire (high bit of the length prefix),
/// and fail-closed against a decompression bomb.
/// </summary>
public class MessageQueueCompressionTests
{
    private static string Payload(int length, char fill = 'a') => new(fill, length);

    private static async Task WaitForAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        DateTime deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The condition was not satisfied in time.");
            }

            await Task.Delay(10);
        }
    }

    private static byte[] Frame(ReadOnlySpan<byte> payload, bool compressed)
    {
        byte[] frame = new byte[LengthPrefixFramer.HeaderSize + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(
            frame, compressed ? payload.Length | LengthPrefixFramer.CompressedFlag : payload.Length);
        payload.CopyTo(frame.AsSpan(LengthPrefixFramer.HeaderSize));
        return frame;
    }

    private static byte[] Brotli(ReadOnlySpan<byte> payload)
    {
        using MemoryStream output = new();
        using (BrotliStream brotli = new(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            brotli.Write(payload);
        }

        return output.ToArray();
    }

    private static byte[] Flatten(FakeByteChannel channel) => channel.Writes.SelectMany(w => w).ToArray();

    /// <summary>Two byte channels wired to each other: everything written to one is fed to the other.</summary>
    private sealed class Loopback
    {
        private int _leftCursor;
        private int _rightCursor;

        public Loopback()
        {
            Left.OnWrite = () => Pump(Left.Writes, ref _leftCursor, Right);
            Right.OnWrite = () => Pump(Right.Writes, ref _rightCursor, Left);
        }

        public FakeByteChannel Left { get; } = new();
        public FakeByteChannel Right { get; } = new();

        private static void Pump(IReadOnlyList<byte[]> writes, ref int cursor, FakeByteChannel destination)
        {
            while (cursor < writes.Count)
            {
                destination.Feed(writes[cursor++]);
            }
        }
    }

    [Fact]
    public void Defaults_AreOffWithTheDocumentedThresholds()
    {
        MessageQueueOptions options = new();

        Assert.False(options.CompressionEnabled);
        Assert.Equal(512, options.CompressionThresholdBytes);
        Assert.Equal(MessageQueueOptions.DefaultMaxFrameLength, options.MaxDecompressedFrameBytes);
    }

    [Fact]
    public async Task DefaultOff_WritesTheUncompressedFrameBytesUnchanged()
    {
        FakeByteChannel channel = new();
        using MessagePipeline pipeline = new(channel, new StringConverter(), new RecordingHandler());
        pipeline.Start();

        await pipeline.SendAsync("hello");
        await WaitForAsync(() => Flatten(channel).Length == LengthPrefixFramer.HeaderSize + 5);

        // Revert probe: the pre-compression wire format, byte for byte, with the high bit clear.
        byte[] expected = Frame(Encoding.UTF8.GetBytes("hello"), compressed: false);
        Assert.Equal(expected, Flatten(channel));
        Assert.Equal(0, pipeline.CompressedSendCount);
    }

    [Fact]
    public async Task AboveThreshold_RoundTripsCompressed()
    {
        Loopback loop = new();
        MessageQueueOptions options = new() { CompressionEnabled = true };
        RecordingHandler received = new();
        using MessagePipeline sender = new(loop.Left, new StringConverter(), new RecordingHandler(), options);
        using MessagePipeline receiver = new(loop.Right, new StringConverter(), received, options);
        receiver.Start();
        sender.Start();

        await sender.SendAsync(Payload(4096));
        await WaitForAsync(() => received.Messages.Count == 1);

        Assert.Equal(Payload(4096), received.Messages[0]);
        Assert.Equal(1, sender.CompressedSendCount);
        Assert.Equal(1, receiver.DecompressedReceiveCount);
        Assert.True(loop.Left.Writes.Sum(w => w.Length) < 4096, "the compressed frame must be smaller than the payload");
        Assert.NotEqual(0, BinaryPrimitives.ReadInt32LittleEndian(loop.Left.Writes[0]) & LengthPrefixFramer.CompressedFlag);
    }

    /// <summary>
    /// A "practically unlimited" byte budget (above int.MaxValue) must not wrap AvailableBytes negative:
    /// the decompression cap then refuses every compressed frame as a rate-limit drop (COM-ARCH-025).
    /// </summary>
    [Fact]
    public async Task HugeByteBurst_StillDecompressesFrames()
    {
        Loopback loop = new();
        MessageQueueOptions options = new()
        {
            CompressionEnabled = true,
            ReceiveRateLimit = new ReceiveRateLimitOptions { BytesPerSecond = long.MaxValue, ByteBurst = long.MaxValue },
        };
        RecordingHandler received = new();
        using MessagePipeline sender = new(loop.Left, new StringConverter(), new RecordingHandler(), options);
        using MessagePipeline receiver = new(loop.Right, new StringConverter(), received, options);
        receiver.Start();
        sender.Start();

        await sender.SendAsync(Payload(4096));
        await WaitForAsync(() => received.Messages.Count == 1);

        Assert.Equal(Payload(4096), received.Messages[0]); // before the fix the negative budget dropped it
        Assert.Equal(0, receiver.DroppedCount);
        Assert.Equal(1, receiver.DecompressedReceiveCount);
    }

    [Fact]
    public async Task BelowThreshold_IsSentUncompressed()
    {
        Loopback loop = new();
        MessageQueueOptions options = new() { CompressionEnabled = true, CompressionThresholdBytes = 512 };
        RecordingHandler received = new();
        using MessagePipeline sender = new(loop.Left, new StringConverter(), new RecordingHandler(), options);
        using MessagePipeline receiver = new(loop.Right, new StringConverter(), received, options);
        receiver.Start();
        sender.Start();

        await sender.SendAsync(Payload(100));
        await WaitForAsync(() => received.Messages.Count == 1);

        Assert.Equal(Payload(100), received.Messages[0]);
        Assert.Equal(0, sender.CompressedSendCount);
        Assert.Equal(Frame(Encoding.UTF8.GetBytes(Payload(100)), compressed: false), loop.Left.Writes[0]);
    }

    [Fact]
    public async Task BudgetMode_StillCompressesPreSerializedPayloads()
    {
        Loopback loop = new();
        MessageQueueOptions options = new() { CompressionEnabled = true, MaxPendingBytes = 1_000_000 };
        RecordingHandler received = new();
        using MessagePipeline sender = new(loop.Left, new StringConverter(), new RecordingHandler(), options);
        using MessagePipeline receiver = new(loop.Right, new StringConverter(), received, options);
        receiver.Start();
        sender.Start();

        await sender.SendAsync(Payload(2048));
        await WaitForAsync(() => received.Messages.Count == 1);

        Assert.Equal(Payload(2048), received.Messages[0]);
        Assert.Equal(1, sender.CompressedSendCount);
        Assert.Equal(1, receiver.DecompressedReceiveCount);
    }

    [Theory]
    [InlineData(1000, 1000)] // exactly at the limit, in an ArrayPool bucket that rounds up to 1024
    [InlineData(1024, 1024)] // exactly at a bucket-aligned limit
    [InlineData(4096, 3000)] // several buckets of growth below the limit
    public async Task DecompressedFrame_WithinTheLimit_IsAccepted(int limit, int expanded)
    {
        FakeByteChannel channel = new();
        RecordingHandler received = new();
        using MessagePipeline pipeline = new(
            channel,
            new StringConverter(),
            received,
            new MessageQueueOptions { CompressionEnabled = true, MaxDecompressedFrameBytes = limit });
        pipeline.Start();

        channel.Feed(Frame(Brotli(Encoding.UTF8.GetBytes(Payload(expanded))), compressed: true));

        await WaitForAsync(() => received.Messages.Count == 1);
        Assert.Equal(Payload(expanded), received.Messages[0]);
        Assert.Equal(1, pipeline.DecompressedReceiveCount);
        Assert.Equal(0, pipeline.DroppedCount);
    }

    [Theory]
    [InlineData(1000, 1001)] // one byte over, yet inside the 1024-byte ArrayPool bucket
    [InlineData(1000, 1024)] // exactly the bucket size the rent rounds up to
    [InlineData(1000, 64 * 1024)] // ~1KB on the wire, 64KB expanded
    [InlineData(4096, 4097)] // one byte over a bucket-aligned limit
    public async Task DecompressionBomb_ClosesTheConnectionAndCountsTheDrop(int limit, int expanded)
    {
        FakeByteChannel channel = new();
        using MessagePipeline pipeline = new(
            channel,
            new StringConverter(),
            new RecordingHandler(),
            new MessageQueueOptions { CompressionEnabled = true, MaxDecompressedFrameBytes = limit });

        DisconnectReason? reason = null;
        TaskCompletionSource<bool> disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        pipeline.Disconnected += (r, _) =>
        {
            reason = r;
            disconnected.TrySetResult(true);
        };
        pipeline.Start();

        channel.Feed(Frame(Brotli(Encoding.UTF8.GetBytes(Payload(expanded))), compressed: true));

        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(DisconnectReason.Error, reason);
        Assert.Equal(0, pipeline.DecompressedReceiveCount);
        Assert.Equal(1, pipeline.DroppedCount);
        Assert.Equal(0, pipeline.ReceivedCount);
    }

    /// <summary>
    /// COM-SEC-002: a compressed frame that expands hugely from a few wire bytes must be billed at its
    /// decompressed size, not its wire size — otherwise the byte budget (the only thing bounding
    /// decompression CPU) pays for a 1 KB frame 100 KB worth of work. The first frame spends most of
    /// the burst; the identical second frame no longer fits and is refused as a rate-limit drop, not
    /// decompressed and not a disconnect (default policy).
    /// </summary>
    [Fact]
    public async Task RateLimit_BillsTheDecompressedSize_NotTheWireSize()
    {
        byte[] frame = Frame(Brotli(Encoding.UTF8.GetBytes(Payload(10_000))), compressed: true);
        FakeByteChannel channel = new();
        RecordingHandler received = new();
        using MessagePipeline pipeline = new(
            channel,
            new StringConverter(),
            received,
            new MessageQueueOptions
            {
                CompressionEnabled = true,
                ReceiveRateLimit = new ReceiveRateLimitOptions { BytesPerSecond = 1, ByteBurst = 12_000 },
            });
        pipeline.Start();

        channel.Feed(frame);
        await WaitForAsync(() => received.Messages.Count == 1);
        Assert.Equal(0, pipeline.DroppedCount);

        channel.Feed(frame);
        await WaitForAsync(() => pipeline.DroppedCount == 1);

        Assert.Single(received.Messages); // the second expansion was never delivered
        Assert.Equal(1, pipeline.ReceivedCount);
        Assert.Equal(1, pipeline.DecompressedReceiveCount);
    }

    [Fact]
    public async Task CompressedFlagWithCompressionOff_IsRejectedInsteadOfMisread()
    {
        FakeByteChannel channel = new();
        using MessagePipeline pipeline = new(channel, new StringConverter(), new RecordingHandler());

        DisconnectReason? reason = null;
        TaskCompletionSource<bool> disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        pipeline.Disconnected += (r, _) =>
        {
            reason = r;
            disconnected.TrySetResult(true);
        };
        pipeline.Start();

        channel.Feed(Frame(Encoding.UTF8.GetBytes("hello"), compressed: true));

        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(DisconnectReason.Error, reason);
        Assert.Equal(1, pipeline.DroppedCount);
        Assert.Equal(0, pipeline.ReceivedCount);
    }

    [Fact]
    public void MessageChannel_CannotEnableCompression()
    {
        Assert.Throws<ArgumentException>(() => new MessagePipeline(
            new FakeMessageChannel(),
            new StringConverter(),
            new RecordingHandler(),
            new MessageQueueOptions { CompressionEnabled = true }));
    }

    [Fact]
    public void ThresholdAndLimit_AreValidated()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new MessageQueueOptions { CompressionThresholdBytes = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new MessageQueueOptions { MaxDecompressedFrameBytes = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new MessageQueueOptions { MaxDecompressedFrameBytes = LengthPrefixFramer.MaxFrameLength + 1 });
    }
}
