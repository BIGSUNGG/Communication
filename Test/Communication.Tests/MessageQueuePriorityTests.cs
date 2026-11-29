using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Communication.Shared.Channels;
using Communication.Shared.Framing;
using Communication.Shared.Messages;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// QoS policy (<see cref="MessageQueueOptions.PriorityLevels"/>, <see cref="SendOptions.Priority"/>,
/// <see cref="MessageQueueOptions.CategoryByteBudgets"/>): the defaults keep the single FIFO queue of
/// 2.x unchanged, higher priority is served first in each rotation, same-priority messages stay FIFO, and
/// the rotation bounds the wait of every level — the intermediate ones included — to
/// <c>(PriorityLevels - 1) * PriorityAntiStarvationBurst</c> messages from the other levels. A category
/// budget refuses only the category that went over.
/// </summary>
public class MessageQueuePriorityTests
{
    private static string Payload(int length) => new('a', length);

    private static async Task WaitForAsync(Func<bool> condition, TimeSpan? timeout = null)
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

    /// <summary>Decodes every frame the fake channel received, in write order (frames may be coalesced).</summary>
    private static string[] FramedTexts(FakeByteChannel channel)
    {
        List<string> texts = new();
        foreach (byte[] write in channel.Writes)
        {
            int offset = 0;
            while (offset + LengthPrefixFramer.HeaderSize <= write.Length)
            {
                int length = BinaryPrimitives.ReadInt32LittleEndian(write.AsSpan(offset)) & 0x7FFF_FFFF;
                offset += LengthPrefixFramer.HeaderSize;
                texts.Add(Encoding.UTF8.GetString(write, offset, length));
                offset += length;
            }
        }

        return texts.ToArray();
    }

    private static MessagePipeline StartPriorityPipeline(FakeByteChannel channel, int levels, int burst)
    {
        MessagePipeline pipeline = new(
            channel,
            new StringConverter(),
            new RecordingHandler(),
            new MessageQueueOptions { PriorityLevels = levels, PriorityAntiStarvationBurst = burst, CoalesceLimitBytes = 64 });
        pipeline.Start();
        return pipeline;
    }

    /// <summary>Queues <paramref name="items"/> while the send loop is blocked on a first write.</summary>
    private static async Task<List<Task>> QueueWhileBlockedAsync(
        MessagePipeline pipeline, FakeByteChannel channel, IEnumerable<(string Text, int Priority)> items)
    {
        channel.BlockWrites();
        Task blocker = pipeline.SendAsync("blocker");
        await channel.WriteEntered.WaitAsync(TimeSpan.FromSeconds(5));

        List<Task> queued = new();
        foreach ((string text, int priority) in items)
        {
            queued.Add(pipeline.SendAsync(text, new SendOptions { Priority = priority }));
        }

        channel.ReleaseWrites();
        queued.Add(blocker);
        return queued;
    }

    [Fact]
    public void DefaultsAreThePreQosBehavior()
    {
        MessageQueueOptions options = new();

        Assert.Equal(1, options.PriorityLevels);
        Assert.Equal(16, options.PriorityAntiStarvationBurst);
        Assert.Null(options.CategoryByteBudgets);
    }

    [Fact]
    public async Task DefaultSingleLevel_KeepsFifoOrder()
    {
        FakeByteChannel channel = new();
        using MessagePipeline pipeline = new(channel, new StringConverter(), new RecordingHandler());
        pipeline.Start();

        for (int i = 0; i < 20; i++)
        {
            await pipeline.SendAsync($"m{i}");
        }

        await WaitForAsync(() => FramedTexts(channel).Length == 20);
        Assert.Equal(Enumerable.Range(0, 20).Select(i => $"m{i}"), FramedTexts(channel));
    }

    [Fact]
    public async Task HigherPriority_LeavesFirst_AndSamePriorityStaysFifo()
    {
        FakeByteChannel channel = new();
        using MessagePipeline pipeline = StartPriorityPipeline(channel, levels: 3, burst: 16);

        List<Task> sends = await QueueWhileBlockedAsync(pipeline, channel, new[]
        {
            ("low1", 0), ("low2", 0), ("high1", 2), ("high2", 2), ("mid", 1),
        });

        await Task.WhenAll(sends);
        await WaitForAsync(() => FramedTexts(channel).Length == 6);
        Assert.Equal(new[] { "blocker", "high1", "high2", "mid", "low1", "low2" }, FramedTexts(channel));
    }

    [Fact]
    public async Task AntiStarvation_ServesTheLowestLevelAfterTheBurst()
    {
        FakeByteChannel channel = new();
        using MessagePipeline pipeline = StartPriorityPipeline(channel, levels: 2, burst: 2);

        List<Task> sends = await QueueWhileBlockedAsync(pipeline, channel, new[]
        {
            ("low", 0), ("high1", 1), ("high2", 1), ("high3", 1), ("high4", 1),
        });

        await Task.WhenAll(sends);
        await WaitForAsync(() => FramedTexts(channel).Length == 6);
        Assert.Equal(new[] { "blocker", "high1", "high2", "low", "high3", "high4" }, FramedTexts(channel));
    }

    [Fact]
    public async Task AntiStarvationDisabled_IsStrictPriority()
    {
        FakeByteChannel channel = new();
        using MessagePipeline pipeline = StartPriorityPipeline(channel, levels: 2, burst: 0);

        List<Task> sends = await QueueWhileBlockedAsync(pipeline, channel, new[]
        {
            ("low", 0), ("high1", 1), ("high2", 1), ("high3", 1),
        });

        await Task.WhenAll(sends);
        await WaitForAsync(() => FramedTexts(channel).Length == 5);
        Assert.Equal(new[] { "blocker", "high1", "high2", "high3", "low" }, FramedTexts(channel));
    }

    [Fact]
    public async Task BurstZero_IsStrictPriorityForIntermediateLevelsToo()
    {
        FakeByteChannel channel = new();
        using MessagePipeline pipeline = StartPriorityPipeline(channel, levels: 3, burst: 0);

        List<Task> sends = await QueueWhileBlockedAsync(pipeline, channel, new[]
        {
            ("low", 0), ("mid", 1), ("high1", 2), ("high2", 2), ("high3", 2),
        });

        await Task.WhenAll(sends);
        await WaitForAsync(() => FramedTexts(channel).Length == 6);
        Assert.Equal(new[] { "blocker", "high1", "high2", "high3", "mid", "low" }, FramedTexts(channel));
    }

    /// <summary>
    /// The documented bound, measured: with <c>(levels - 1) * burst</c> messages from the other levels
    /// served between two turns of a level, no level can be starved — the middle levels are the ones a
    /// highest-versus-lowest-only rule used to starve completely.
    /// </summary>
    [Theory]
    [InlineData(3, 2)] // the tightest three-level rotation: high, high, mid, mid, low, low
    [InlineData(3, 4)]
    [InlineData(4, 1)] // four levels, one message per turn
    public async Task MoreThanTwoLevels_ServeEveryLevelWithinTheRotationBound(int levels, int burst)
    {
        const int PerLevel = 12;
        FakeByteChannel channel = new();
        using MessagePipeline pipeline = StartPriorityPipeline(channel, levels, burst);

        List<(string Text, int Priority)> items = new();
        for (int level = 0; level < levels; level++)
        {
            for (int i = 0; i < PerLevel; i++)
            {
                items.Add(($"L{level}-{i}", level));
            }
        }

        List<Task> sends = await QueueWhileBlockedAsync(pipeline, channel, items);
        await Task.WhenAll(sends);
        await WaitForAsync(() => FramedTexts(channel).Length == 1 + items.Count);

        string[] served = FramedTexts(channel).Skip(1).ToArray(); // the blocker went first
        Assert.Equal(items.Count, served.Length);

        int bound = (levels - 1) * burst;
        for (int level = 0; level < levels; level++)
        {
            string prefix = $"L{level}-";
            int[] turns = served
                .Select((text, index) => (text, index))
                .Where(entry => entry.text.StartsWith(prefix, StringComparison.Ordinal))
                .Select(entry => entry.index)
                .ToArray();

            Assert.Equal(PerLevel, turns.Length);
            Assert.True(
                turns[0] <= bound,
                $"level {level} waited {turns[0]} messages for its first turn; the documented bound is {bound}.");
            for (int i = 1; i < turns.Length; i++)
            {
                int others = turns[i] - turns[i - 1] - 1;
                Assert.True(
                    others <= bound,
                    $"level {level} waited {others} messages between turns {i - 1} and {i}; the documented bound is {bound}.");
            }
        }
    }

    [Fact]
    public async Task CategoryBudget_RefusesOnlyTheOversizedCategory_AndReleasesOnSend()
    {
        FakeByteChannel channel = new();
        using MessagePipeline pipeline = new(
            channel,
            new StringConverter(),
            new RecordingHandler(),
            new MessageQueueOptions
            {
                CategoryByteBudgets = new Dictionary<string, long> { ["bulk"] = 100 },
                CoalesceLimitBytes = 64,
            });
        channel.BlockWrites();
        pipeline.Start();

        Task blocker = pipeline.SendAsync("blocker", new SendOptions { Category = "bulk" });
        await channel.WriteEntered.WaitAsync(TimeSpan.FromSeconds(5));

        Task first = pipeline.SendAsync(Payload(60), new SendOptions { Category = "bulk" }); // 60 of 100
        SendRejectedException rejection = await Assert.ThrowsAsync<SendRejectedException>(
            () => pipeline.SendAndFlushAsync(Payload(60), new SendOptions { Category = "bulk" })); // 120 > 100
        Assert.Contains("category 'bulk'", rejection.Message);
        Task unbudgeted = pipeline.SendAsync(Payload(60), new SendOptions { Category = "chat" }); // no budget entry

        Assert.Equal(3, pipeline.PendingMessages); // blocker (blocked in write) + first + unbudgeted
        Assert.Equal(0, pipeline.PendingBytes); // no total budget → byte accounting stays off
        Assert.Equal(1, pipeline.SendFailedCount);
        Assert.True(pipeline.IsChannelConnected);

        channel.ReleaseWrites();
        await Task.WhenAll(blocker, first, unbudgeted);
        await WaitForAsync(() => FramedTexts(channel).Length == 3);

        // The first "bulk" message retired, so its 60 bytes were returned: another one fits again.
        Task second = pipeline.SendAsync(Payload(60), new SendOptions { Category = "bulk" });
        await Task.WhenAll(second);
        await WaitForAsync(() => FramedTexts(channel).Length == 4);
        Assert.Equal(1, pipeline.SendFailedCount);
    }

    [Fact]
    public async Task PriorityAboveTheConfiguredLevels_IsRejected()
    {
        FakeByteChannel channel = new();
        using MessagePipeline pipeline = new(channel, new StringConverter(), new RecordingHandler());
        pipeline.Start();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => pipeline.SendAsync("x", new SendOptions { Priority = 1 }));
    }

    [Fact]
    public void InvalidPriorityOptions_AreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new MessageQueueOptions { PriorityLevels = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new MessageQueueOptions { PriorityLevels = MessageQueueOptions.MaxPriorityLevels + 1 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new MessageQueueOptions { PriorityAntiStarvationBurst = -1 });
        Assert.Throws<ArgumentException>(
            () => new MessageQueueOptions { CategoryByteBudgets = new Dictionary<string, long> { [""] = 1 } });
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new MessageQueueOptions { CategoryByteBudgets = new Dictionary<string, long> { ["bulk"] = 0 } });
    }
}
