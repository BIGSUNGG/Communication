using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Communication.Shared.Messages;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// Send-byte budget (<see cref="MessageQueueOptions.MaxPendingBytes"/>): the default stays unlimited, an
/// over-budget message is refused through the existing rejection path, and the byte balance always returns
/// to zero — no matter whether the item was sent, refused, cancelled or drained.
/// </summary>
public class MessageQueueBudgetTests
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

    [Fact]
    public void DefaultIsUnlimited()
    {
        Assert.Null(new MessageQueueOptions().MaxPendingBytes);
    }

    [Fact]
    public void NonPositiveBudget_IsRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new MessageQueueOptions { MaxPendingBytes = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new MessageQueueOptions { MaxPendingBytes = -1 });
    }

    [Fact]
    public void UnlimitedByDefault_LargeBacklogIsAccepted()
    {
        var channel = new FakeByteChannel();
        channel.BlockWrites();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), new RecordingHandler());
        pipeline.Start();

        for (int i = 0; i < 64; i++)
        {
            _ = pipeline.SendAsync(Payload(1024));
        }

        Assert.Equal(0, pipeline.PendingBytes); // accounting stays off while the budget is unset
        Assert.Equal(64, pipeline.PendingMessages);

        channel.ReleaseWrites();
        Assert.True(pipeline.IsChannelConnected);
    }

    [Fact]
    public async Task OverBudgetSend_IsRefusedAndTheBalanceIsRestored()
    {
        var channel = new FakeByteChannel();
        channel.BlockWrites();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), new RecordingHandler(), new MessageQueueOptions { MaxPendingBytes = 100 });
        pipeline.Start();

        await pipeline.SendAsync(Payload(40));
        await pipeline.SendAsync(Payload(40));
        await WaitForAsync(() => pipeline.PendingBytes == 80);

        SendRejectedException rejection = await Assert.ThrowsAsync<SendRejectedException>(
            () => pipeline.SendAndFlushAsync(Payload(40)));

        Assert.Contains("send budget of 100", rejection.Message);
        Assert.Equal(1, pipeline.SendFailedCount);
        Assert.Equal(80, pipeline.PendingBytes); // the refused message never entered the queue

        channel.ReleaseWrites();
        await WaitForAsync(() => pipeline.PendingBytes == 0);
        Assert.Equal(0, pipeline.PendingMessages);
        Assert.Equal(2, pipeline.SentCount);
        Assert.True(pipeline.IsChannelConnected);
    }

    [Fact]
    public async Task ConcurrentSends_LeaveExactlyTheQueuedResidual()
    {
        const int count = 50;
        var channel = new FakeByteChannel();
        channel.BlockWrites();
        using var pipeline = new MessagePipeline(
            channel,
            new StringConverter(),
            new RecordingHandler(),
            new MessageQueueOptions { MaxPendingBytes = 1_000_000 });
        pipeline.Start();

        await Task.WhenAll(Enumerable.Range(0, count).Select(_ => pipeline.SendAsync(Payload(10))));

        Assert.Equal(count * 10, pipeline.PendingBytes);
        Assert.Equal(count, pipeline.PendingMessages);

        channel.ReleaseWrites();
        await WaitForAsync(() => pipeline.PendingBytes == 0 && pipeline.PendingMessages == 0);
        Assert.Equal(count, pipeline.SentCount);
    }

    [Fact]
    public async Task DisposeWithQueuedItems_ReturnsTheWholeBalance()
    {
        var channel = new FakeByteChannel();
        channel.BlockWrites();
        var pipeline = new MessagePipeline(channel, new StringConverter(), new RecordingHandler(), new MessageQueueOptions { MaxPendingBytes = 1_000 });
        pipeline.Start();

        await pipeline.SendAsync(Payload(10));
        await pipeline.SendAsync(Payload(10));
        await WaitForAsync(() => pipeline.PendingBytes == 20);

        pipeline.Dispose();
        channel.ReleaseWrites(); // the fake channel ignores cancellation — a real one completes the write on cancel
        await WaitForAsync(() => pipeline.PendingBytes == 0 && pipeline.PendingMessages == 0);
    }

    [Fact]
    public async Task SerializationFailure_ReleasesTheReservation()
    {
        var channel = new FakeByteChannel();
        channel.BlockWrites();
        using var pipeline = new MessagePipeline(
            channel,
            new SelectiveThrowingConverter("boom"),
            new RecordingHandler(),
            new MessageQueueOptions { MaxPendingBytes = 1_000 });
        pipeline.Start();

        await pipeline.SendAsync(Payload(10));
        await WaitForAsync(() => pipeline.PendingBytes == 10);

        await pipeline.SendAsync("boom"); // the caller thread serializes in budget mode

        Assert.Equal(1, pipeline.SendFailedCount);
        Assert.Equal(10, pipeline.PendingBytes);
        channel.ReleaseWrites();
        await WaitForAsync(() => pipeline.PendingBytes == 0);
    }

    [Fact]
    public async Task RejectedSendDoesNotPoisonLaterSends()
    {
        var channel = new FakeByteChannel();
        channel.BlockWrites();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), new RecordingHandler(), new MessageQueueOptions { MaxPendingBytes = 20 });
        pipeline.Start();

        await pipeline.SendAsync(Payload(20));
        await WaitForAsync(() => pipeline.PendingBytes == 20);
        await Assert.ThrowsAsync<SendRejectedException>(() => pipeline.SendAndFlushAsync(Payload(1)));

        channel.ReleaseWrites();
        await WaitForAsync(() => pipeline.PendingBytes == 0);

        await pipeline.SendAndFlushAsync(Payload(5)); // the budget is free again
        Assert.Equal(2, pipeline.SentCount);
    }
}
