using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Connection;
using Communication.Shared.Messages;
using Communication.Shared.Streaming;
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

    /// <summary>"Default off" also means no limiter object exists — a limiter wired by default is a regression.</summary>
    private static void AssertNoReceiveLimiter(MessagePipeline pipeline)
    {
        FieldInfo? field = typeof(MessagePipeline).GetField("_receiveLimiter", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        Assert.Null(field!.GetValue(pipeline));
    }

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
        Assert.True(tap.Any("communication.rate_limit.rejected", transport, "action", "drop"));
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
        string transport = NewTransport();
        using var tap = new MetricTap();
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        DisconnectReason? disconnect = null;
        Exception? exception = null;
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler, Limited(new ReceiveRateLimitOptions
        {
            MessagesPerSecond = 0.001,
            MessageBurst = 1,
            Policy = ReceiveLimitPolicy.Disconnect,
        }))
        {
            Transport = transport,
        };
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
        // The accepted frame is dispatched by the drain that runs after the reader loop ends, so the
        // disconnect notice can arrive first (2026-12-01 full-suite flake: empty collection here).
        await WaitUntilAsync(() => handler.Messages.Count == 1);
        Assert.Single(handler.Messages);
        Assert.Equal(1, tap.Count("communication.rate_limit.rejected", transport));
        Assert.True(tap.Any("communication.rate_limit.rejected", transport, "reason", "messages"));
        Assert.True(tap.Any("communication.rate_limit.rejected", transport, "action", "disconnect"));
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

        AssertNoReceiveLimiter(pipeline);
        pipeline.Start();

        // Twice the burst a rate of 100/s would derive, so even an accidentally installed limiter drops.
        for (int i = 0; i < 200; i++)
        {
            FeedFrame(channel, "unlimited");
        }

        await WaitUntilAsync(() => handler.Messages.Count == 200);

        Assert.Equal(0, pipeline.DroppedCount);
        Assert.Null(disconnect);
        Assert.Equal(0, tap.Count("communication.rate_limit.rejected", transport));
    }

    [Fact]
    public void MessageChannelPipeline_DefaultOptions_HasNoReceiveLimiter()
    {
        using var pipeline = new MessagePipeline(new FakeMessageChannel(), new StringConverter(), new RecordingHandler());

        AssertNoReceiveLimiter(pipeline);
    }

    [Fact]
    public async Task ByteRefusal_DoesNotConsumeTheMessageBudget()
    {
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler, Limited(new ReceiveRateLimitOptions
        {
            MessagesPerSecond = 0.001,
            MessageBurst = 10,
            BytesPerSecond = 1,
            ByteBurst = 30,
        }));
        pipeline.Start();

        FeedFrame(channel, new string('x', 40)); // refused by bytes: must spend no message token either
        for (int i = 0; i < 10; i++)
        {
            FeedFrame(channel, "y");
        }

        await WaitUntilAsync(() => handler.Messages.Count + pipeline.DroppedCount >= 11);

        Assert.Equal(10, handler.Messages.Count); // a partial spend would leave only 9
        Assert.Equal(1, pipeline.DroppedCount);
    }

    [Fact]
    public async Task DerivedMessageBurst_IsOneSecondsWorth()
    {
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler, Limited(new ReceiveRateLimitOptions
        {
            MessagesPerSecond = 3, // no explicit burst: three fit, the fourth is over the limit
        }));
        pipeline.Start();

        for (int i = 0; i < 4; i++)
        {
            FeedFrame(channel, "x");
        }

        await WaitUntilAsync(() => handler.Messages.Count + pipeline.DroppedCount >= 4);

        Assert.Equal(3, handler.Messages.Count);
        Assert.Equal(1, pipeline.DroppedCount);
    }

    [Fact]
    public async Task DerivedMessageBurst_OfASubOneRate_IsStillOne()
    {
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler, Limited(new ReceiveRateLimitOptions
        {
            MessagesPerSecond = 0.4,
        }));
        pipeline.Start();

        FeedFrame(channel, "x");
        FeedFrame(channel, "y");

        await WaitUntilAsync(() => handler.Messages.Count + pipeline.DroppedCount >= 2);

        Assert.Single(handler.Messages);
        Assert.Equal(1, pipeline.DroppedCount);
    }

    [Fact]
    public async Task DerivedMessageBurst_OfAFractionalRate_IsRoundedUp()
    {
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler, Limited(new ReceiveRateLimitOptions
        {
            MessagesPerSecond = 2.5, // ceil(2.5) = 3: a floor implementation admits only two
        }));
        pipeline.Start();

        for (int i = 0; i < 4; i++)
        {
            FeedFrame(channel, "x");
        }

        await WaitUntilAsync(() => handler.Messages.Count + pipeline.DroppedCount >= 4);

        Assert.Equal(3, handler.Messages.Count);
        Assert.Equal(1, pipeline.DroppedCount);
    }

    [Fact]
    public async Task DerivedMessageBurst_OfARateJustOverAnInteger_IsRoundedUp()
    {
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler, Limited(new ReceiveRateLimitOptions
        {
            MessagesPerSecond = 3.0001, // ceil = 4: both floor and round-to-nearest admit only three
        }));
        pipeline.Start();

        for (int i = 0; i < 5; i++)
        {
            FeedFrame(channel, "x");
        }

        await WaitUntilAsync(() => handler.Messages.Count + pipeline.DroppedCount >= 5);

        Assert.Equal(4, handler.Messages.Count);
        Assert.Equal(1, pipeline.DroppedCount);
    }

    [Fact]
    public async Task ByteBurst_UpToTheCapacity_IsAccepted_AndTheNextFrameIsDropped()
    {
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler, Limited(new ReceiveRateLimitOptions
        {
            BytesPerSecond = 1,
            ByteBurst = 30,
        }));
        pipeline.Start();

        for (int i = 0; i < 3; i++)
        {
            FeedFrame(channel, new string('x', 10)); // exactly 30 bytes of burst
        }

        FeedFrame(channel, new string('y', 10));

        await WaitUntilAsync(() => handler.Messages.Count + pipeline.DroppedCount >= 4);

        Assert.Equal(3, handler.Messages.Count);
        Assert.Equal(1, pipeline.DroppedCount);
    }

    [Fact]
    public async Task DerivedByteBurst_IsOneSecondsWorth()
    {
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler, Limited(new ReceiveRateLimitOptions
        {
            BytesPerSecond = 3, // no explicit burst: three one-byte frames fit
        }));
        pipeline.Start();

        for (int i = 0; i < 4; i++)
        {
            FeedFrame(channel, "x");
        }

        await WaitUntilAsync(() => handler.Messages.Count + pipeline.DroppedCount >= 4);

        Assert.Equal(3, handler.Messages.Count);
        Assert.Equal(1, pipeline.DroppedCount);
    }

    [Fact]
    public void Limiter_ConcurrentCalls_NeverAdmitMoreThanTheBurst()
    {
        var limiter = new ReceiveRateLimiter(new ReceiveRateLimitOptions
        {
            MessagesPerSecond = 0.001,
            MessageBurst = 100,
        });
        int allowed = 0;

        Parallel.For(0, 400, _ =>
        {
            if (limiter.TryAcquire(1) == ReceiveLimitResult.Allowed)
            {
                Interlocked.Increment(ref allowed);
            }
        });

        Assert.Equal(100, allowed);
    }

    [Fact]
    public async Task StreamFrames_DoNotConsumeTheMessageBudget()
    {
        var left = new FakeByteChannel();
        var right = new FakeByteChannel();
        int leftCursor = 0;
        int rightCursor = 0;
        left.OnWrite = () =>
        {
            while (leftCursor < left.Writes.Count)
            {
                right.Feed(left.Writes[leftCursor++]);
            }
        };
        right.OnWrite = () =>
        {
            while (rightCursor < right.Writes.Count)
            {
                left.Feed(right.Writes[rightCursor++]);
            }
        };

        var options = new MessageQueueOptions
        {
            Streams = new StreamOptions(),
            ReceiveRateLimit = new ReceiveRateLimitOptions { MessagesPerSecond = 0.001, MessageBurst = 1 },
        };
        var handler = new RecordingHandler();
        var opened = new ConcurrentQueue<IStreamHandle>();
        using var opener = new MessagePipeline(left, new StringConverter(), new RecordingHandler(), options);
        using var accepter = new MessagePipeline(right, new StringConverter(), handler, options);
        accepter.StreamOpened += (_, e) => opened.Enqueue(e.Stream);
        accepter.Start();
        opener.Start();

        using IStreamHandle outgoing = await opener.OpenStreamAsync("feed");
        await outgoing.WriteAsync(Encoding.UTF8.GetBytes("ping"));
        await WaitUntilAsync(() => !opened.IsEmpty);

        await opener.SendAsync("one");
        await opener.SendAsync("two");

        await WaitUntilAsync(() => handler.Messages.Count + accepter.DroppedCount >= 2);

        Assert.True(opened.TryPeek(out _)); // the open frame itself was not rate-limited
        Assert.Equal(1, accepter.DroppedCount); // only the second message
        Assert.Equal("one", Assert.Single(handler.Messages));
    }

    [Fact]
    public async Task MessageChannelPath_DropsOverLimit_WithoutDisconnecting()
    {
        string transport = NewTransport();
        using var tap = new MetricTap();
        var channel = new FakeMessageChannel();
        var handler = new RecordingHandler();
        DisconnectReason? disconnect = null;
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler, Limited(new ReceiveRateLimitOptions
        {
            MessagesPerSecond = 0.001,
            MessageBurst = 1,
        }))
        {
            Transport = transport,
        };
        pipeline.Disconnected += (reason, _) => disconnect = reason;
        pipeline.Start();

        channel.RaiseReceived(Encoding.UTF8.GetBytes("hello"));
        channel.RaiseReceived(Encoding.UTF8.GetBytes("again"));

        await WaitUntilAsync(() => pipeline.DroppedCount >= 1 && handler.Messages.Count == 1);

        Assert.Equal(1, pipeline.DroppedCount);
        Assert.Single(handler.Messages);
        Assert.Equal("hello", handler.Messages[0]);
        Assert.Null(disconnect);
        Assert.True(tap.Any("communication.rate_limit.rejected", transport, "reason", "messages"));
        Assert.True(tap.Any("communication.rate_limit.rejected", transport, "action", "drop"));
    }

    [Fact]
    public async Task MessageChannelPath_DisconnectPolicy_DisconnectsWithRateLimitReason()
    {
        string transport = NewTransport();
        using var tap = new MetricTap();
        var channel = new FakeMessageChannel();
        var handler = new RecordingHandler();
        DisconnectReason? disconnect = null;
        Exception? exception = null;
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler, Limited(new ReceiveRateLimitOptions
        {
            MessagesPerSecond = 0.001,
            MessageBurst = 1,
            Policy = ReceiveLimitPolicy.Disconnect,
        }))
        {
            Transport = transport,
        };
        pipeline.Disconnected += (reason, error) =>
        {
            disconnect = reason;
            exception = error;
        };
        pipeline.Start();

        channel.RaiseReceived(Encoding.UTF8.GetBytes("hello"));
        channel.RaiseReceived(Encoding.UTF8.GetBytes("again"));

        await WaitUntilAsync(() => disconnect is not null);

        Assert.Equal(DisconnectReason.RateLimit, disconnect);
        Assert.NotNull(exception);
        Assert.Equal(1, pipeline.DroppedCount);

        // The notification is raised on the read loop while the accepted frame is dispatched on the
        // dispatch loop, so the message can still be in flight here; the drain delivers it either way.
        await WaitUntilAsync(() => handler.Messages.Count == 1);

        Assert.Single(handler.Messages);
        Assert.True(tap.Any("communication.rate_limit.rejected", transport, "reason", "messages"));
        Assert.True(tap.Any("communication.rate_limit.rejected", transport, "action", "disconnect"));
    }

    /// <summary>Handler that holds every message at the gate before counting it as delivered.</summary>
    private sealed class GatedHandler : IMessageHandler
    {
        private readonly ManualResetEventSlim _gate;

        public GatedHandler(ManualResetEventSlim gate) => _gate = gate;

        public int Delivered;

        public void HandleMessage(object message)
        {
            _gate.Wait(TimeSpan.FromSeconds(10));
            Interlocked.Increment(ref Delivered);
        }
    }

    [Fact]
    public async Task DisconnectPolicy_NotificationIsNotHeldBackByAHandler_AndTheAcceptedFrameIsStillDelivered()
    {
        var channel = new FakeMessageChannel();
        using var gate = new ManualResetEventSlim(false);
        var handler = new GatedHandler(gate);
        DisconnectReason? disconnect = null;
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler, Limited(new ReceiveRateLimitOptions
        {
            MessagesPerSecond = 0.001,
            MessageBurst = 1,
            Policy = ReceiveLimitPolicy.Disconnect,
        }));
        pipeline.Disconnected += (reason, _) => disconnect = reason;
        pipeline.Start();

        channel.RaiseReceived(Encoding.UTF8.GetBytes("hello")); // accepted, the dispatch loop blocks in the handler
        channel.RaiseReceived(Encoding.UTF8.GetBytes("again")); // over the burst: the connection is dropped

        await WaitUntilAsync(() => disconnect is not null);

        // Connection loss must not wait for application handler work, even though that leaves the
        // accepted frame in flight; the dispatch drain still delivers it after the notification.
        Assert.Equal(DisconnectReason.RateLimit, disconnect);
        Assert.Equal(0, Volatile.Read(ref handler.Delivered));

        gate.Set();

        await WaitUntilAsync(() => Volatile.Read(ref handler.Delivered) == 1);
        Assert.Equal(1, handler.Delivered);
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
    public void ByteBudget_SaturatesAtIntMaxValue()
    {
        // int.MaxValue is the largest burst the decompression budget (an int) can represent, and no
        // single frame can exceed it, so an over-int budget is capped in the bucket itself. That keeps
        // the value non-negative on runtimes whose float→int conversion wraps (Mono/.NET Framework —
        // Unity targets), instead of relying on .NET Core's saturating conversion.
        var limiter = new ReceiveRateLimiter(
            new ReceiveRateLimitOptions { BytesPerSecond = long.MaxValue, ByteBurst = long.MaxValue });
        FieldInfo? field = typeof(ReceiveRateLimiter).GetField("_bytes", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var bucket = (TokenBucket?)field!.GetValue(limiter);

        Assert.NotNull(bucket);
        Assert.Equal((double)int.MaxValue, bucket!.Available); // before the fix: 9.2E18
        Assert.Equal(int.MaxValue, limiter.AvailableBytes);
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
