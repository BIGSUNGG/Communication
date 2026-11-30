using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;
using Communication.Shared.Connection;
using Communication.Shared.Messages;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// Inbound rate limit (COM-F09): the token buckets refuse sustained floods, allow a burst, honor the
/// drop/disconnect policy, and stay completely off when unconfigured.
/// </summary>
public class ReceiveRateLimitTests
{
    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        DateTime deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The condition was not satisfied in time.");
            }

            await Task.Delay(10);
        }
    }

    private static void FeedFrame(FakeByteChannel channel, string message)
    {
        byte[] payload = Encoding.UTF8.GetBytes(message);
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        channel.Feed(header);
        channel.Feed(payload);
    }

    private static MessageQueueOptions Limited(ReceiveRateLimitOptions limit) => new() { ReceiveRateLimit = limit };

    private static string NewTransport() => "test-" + Guid.NewGuid().ToString("N");

    [Fact]
    public async Task MessageRate_OverBurst_DropsAndKeepsTheConnection()
    {
        string transport = NewTransport();
        using var tap = new MetricTap();
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        DisconnectReason? disconnect = null;
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler, Limited(new ReceiveRateLimitOptions
        {
            MessagesPerSecond = 0.001, // effectively no refill during the test
            MessageBurst = 2,
        }))
        {
            Transport = transport,
        };
        pipeline.Disconnected += (reason, _) => disconnect = reason;
        pipeline.Start();

        FeedFrame(channel, "one");
        FeedFrame(channel, "two");
        FeedFrame(channel, "three");

        await WaitUntilAsync(() => pipeline.DroppedCount >= 1 && handler.Messages.Count >= 2);

        Assert.Equal(2, handler.Messages.Count);
        Assert.Equal(1, pipeline.DroppedCount);
        Assert.Null(disconnect); // Drop policy: the flood costs messages, not the session
        Assert.True(tap.Any("communication.rate_limit.rejected", transport, "reason", "messages"));
        Assert.True(tap.Any("communication.rate_limit.rejected", transport, "action", "drop"));
    }

    [Fact]
    public async Task ByteRate_LargeFrameOverTheBucket_IsDropped()
    {
        string transport = NewTransport();
        using var tap = new MetricTap();
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler, Limited(new ReceiveRateLimitOptions
        {
            BytesPerSecond = 1, // 1 byte/s: no meaningful refill during the test
            ByteBurst = 30,
        }))
        {
            Transport = transport,
        };
        pipeline.Start();

        FeedFrame(channel, new string('x', 20)); // 20 of 30 tokens
        FeedFrame(channel, new string('y', 20)); // 20 > 10 left

        await WaitUntilAsync(() => pipeline.DroppedCount >= 1 && handler.Messages.Count == 1);

        Assert.Equal(1, pipeline.DroppedCount);
        Assert.True(tap.Any("communication.rate_limit.rejected", transport, "reason", "bytes"));
    }

    [Fact]
    public async Task Burst_UpToTheConfiguredCapacity_IsAccepted()
    {
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler, Limited(new ReceiveRateLimitOptions
        {
            MessagesPerSecond = 1,
            MessageBurst = 4,
        }));
        pipeline.Start();

        for (int i = 0; i < 4; i++)
        {
            FeedFrame(channel, "burst");
        }

        await WaitUntilAsync(() => handler.Messages.Count == 4);

        Assert.Equal(0, pipeline.DroppedCount); // a same-size spike is not abuse
    }

    [Fact]
    public async Task DisconnectPolicy_OverLimit_DisconnectsWithRateLimitReason()
    {
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        DisconnectReason? disconnect = null;
        Exception? exception = null;
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler, Limited(new ReceiveRateLimitOptions
        {
            MessagesPerSecond = 0.001,
            MessageBurst = 1,
            Policy = ReceiveLimitPolicy.Disconnect,
        }));
        pipeline.Disconnected += (reason, error) =>
        {
            disconnect = reason;
            exception = error;
        };
        pipeline.Start();

        FeedFrame(channel, "one");
        FeedFrame(channel, "two");

        await WaitUntilAsync(() => disconnect is not null);

        Assert.Equal(DisconnectReason.RateLimit, disconnect);
        Assert.NotNull(exception);
        Assert.Equal(1, pipeline.DroppedCount);
        Assert.Single(handler.Messages);
    }

    [Fact]
    public async Task DefaultOff_FloodIsAccepted_WithoutRateLimitInstrumentation()
    {
        string transport = NewTransport();
        using var tap = new MetricTap();
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        DisconnectReason? disconnect = null;
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler) { Transport = transport };
        pipeline.Disconnected += (reason, _) => disconnect = reason;
        pipeline.Start();

        for (int i = 0; i < 100; i++)
        {
            FeedFrame(channel, "unlimited");
        }

        await WaitUntilAsync(() => handler.Messages.Count == 100);

        Assert.Equal(0, pipeline.DroppedCount);
        Assert.Null(disconnect);
        Assert.Equal(0, tap.Count("communication.rate_limit.rejected", transport));
    }

    [Fact]
    public async Task MessageChannelPath_DropsOverLimit_WithoutDisconnecting()
    {
        var channel = new FakeMessageChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler, Limited(new ReceiveRateLimitOptions
        {
            MessagesPerSecond = 0.001,
            MessageBurst = 1,
        }));
        pipeline.Start();

        channel.RaiseReceived(Encoding.UTF8.GetBytes("hello"));
        channel.RaiseReceived(Encoding.UTF8.GetBytes("again"));

        await WaitUntilAsync(() => pipeline.DroppedCount >= 1 && handler.Messages.Count == 1);

        Assert.Equal(1, pipeline.DroppedCount);
        Assert.Single(handler.Messages);
        Assert.Equal("hello", handler.Messages[0]);
    }

    [Fact]
    public void Options_InvalidValues_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReceiveRateLimitOptions { MessagesPerSecond = -1 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReceiveRateLimitOptions { MessagesPerSecond = double.NaN });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReceiveRateLimitOptions { MessagesPerSecond = double.PositiveInfinity });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReceiveRateLimitOptions { MessageBurst = -1 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReceiveRateLimitOptions { BytesPerSecond = -1 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReceiveRateLimitOptions { ByteBurst = -1 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReceiveRateLimitOptions { Policy = (ReceiveLimitPolicy)99 });
    }

    [Fact]
    public void Pipeline_ConfiguredWithoutAnyRate_Throws()
    {
        var channel = new FakeByteChannel();
        Assert.Throws<ArgumentException>(() => new MessagePipeline(
            channel,
            new StringConverter(),
            new RecordingHandler(),
            Limited(new ReceiveRateLimitOptions())));
    }

    [Fact]
    public void TokenBucket_RefillsAtTheRate_AndNeverExceedsCapacity()
    {
        long start = Stopwatch.GetTimestamp();
        var bucket = new TokenBucket(100, 50, start);

        Assert.True(bucket.Has(50)); // starts full
        bucket.Take(50);
        Assert.False(bucket.Has(1));

        bucket.Refill(start + (Stopwatch.Frequency / 10)); // 100ms at 100/s
        Assert.True(bucket.Has(10));
        Assert.False(bucket.Has(10.5));

        bucket.Refill(start + (Stopwatch.Frequency * 60)); // a minute idle is still capped at the burst
        Assert.True(bucket.Has(50));
        Assert.False(bucket.Has(50.5));
    }
}
