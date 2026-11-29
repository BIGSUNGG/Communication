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
/// 2.x unchanged, higher priority leaves first, same-priority messages stay FIFO, a low level cannot be
/// starved forever, and a category budget refuses only the category that went over.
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
