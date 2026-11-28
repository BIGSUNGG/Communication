using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Connection;
using Communication.Shared.Messages;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// Send accounting on the message-channel path (F03.4): every item that leaves the send queue is retired
/// exactly once — success, isolation, serialization failure, transport failure, or cancellation — so
/// <see cref="MessagePipeline.PendingMessages"/> and <see cref="MessagePipeline.PendingBytes"/> return to
/// zero and never go negative. Driven through <see cref="FakeMessageChannel"/>, not the byte channel.
/// </summary>
public class MessageSendAccountingTests
{
    private static string Payload(int length) => new('a', length);

    /// <summary>Waits for the residual to reach zero, failing fast on negative accounting (a double release).</summary>
    private static async Task AssertAccountingReturnsToZeroAsync(MessagePipeline pipeline)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (true)
        {
            long messages = pipeline.PendingMessages;
            long bytes = pipeline.PendingBytes;
            if (messages == 0 && bytes == 0)
            {
                return;
            }

            Assert.True(messages >= 0 && bytes >= 0, $"send accounting went negative: messages={messages} bytes={bytes}");
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail($"send accounting did not return to zero: messages={messages} bytes={bytes}");
            }

            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task TransportFailure_RetiresTheInFlightItem_AndDrainsTheQueue()
    {
        var channel = new FakeMessageChannel();
        var pipeline = new MessagePipeline(channel, new StringConverter(), new RecordingHandler());

        DisconnectReason? reason = null;
        pipeline.Disconnected += (r, _) => reason = r;
        pipeline.Start();

        // Two queued messages; the first is inside the channel when it starts failing, so the second
        // is still queued and must be drained by the send loop's shutdown path.
        channel.BlockSends();
        await pipeline.SendAsync(Payload(10));
        await pipeline.SendAsync(Payload(10));
        await channel.SendEntered.WaitAsync(TimeSpan.FromSeconds(5));
        channel.FailSend(new IOException("wire exploded"));
        channel.ReleaseSends();

        await WaitUntilAsync(() => reason != null);
        await AssertAccountingReturnsToZeroAsync(pipeline);
        Assert.Equal(DisconnectReason.Error, reason);
        Assert.Equal(0, pipeline.SentCount);
        Assert.Equal(0, pipeline.SendFailedCount); // a transport failure disconnects; it is not an isolated send
    }

    [Fact]
    public async Task CancelledInFlightSend_ReleasesTheReservedBudget()
    {
        var channel = new FakeMessageChannel();
        channel.BlockSends();
        var pipeline = new MessagePipeline(channel, new StringConverter(), new RecordingHandler(), new MessageQueueOptions { MaxPendingBytes = 1_000 });
        pipeline.Start();

        await pipeline.SendAsync(Payload(10));
        await channel.SendEntered.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, pipeline.PendingMessages);
        Assert.Equal(10, pipeline.PendingBytes);

        // Dispose cancels the token the send loop passes to the channel, so the blocked send throws.
        pipeline.Dispose();

        await AssertAccountingReturnsToZeroAsync(pipeline);
        Assert.Equal(0, pipeline.SentCount);
    }

    [Fact]
    public async Task IsolatedSend_RetiresOnce_AndKeepsSending()
    {
        var channel = new FakeMessageChannel();
        var pipeline = new MessagePipeline(channel, new StringConverter(), new RecordingHandler(), new MessageQueueOptions { MaxPendingBytes = 1_000 });
        pipeline.Start();

        channel.FailSend(new SendRejectedException("peer queue is full"));

        await Assert.ThrowsAsync<SendRejectedException>(() => pipeline.SendAndFlushAsync(Payload(10)));
        await AssertAccountingReturnsToZeroAsync(pipeline); // exact zero, not -1 from a second release
        Assert.Equal(1, pipeline.SendFailedCount);

        channel.ClearSendFailure();
        await pipeline.SendAndFlushAsync(Payload(5)); // the session keeps sending after an isolated message
        Assert.Equal(1, pipeline.SentCount);
        await AssertAccountingReturnsToZeroAsync(pipeline);
    }

    [Fact]
    public async Task CallerCancelledFlush_KeepsTheMessageQueued_ThenLaterSendsWork()
    {
        var channel = new FakeMessageChannel();
        channel.BlockSends();
        var pipeline = new MessagePipeline(channel, new StringConverter(), new RecordingHandler(), new MessageQueueOptions { MaxPendingBytes = 1_000 });
        pipeline.Start();

        using var cancellation = new CancellationTokenSource();
        Task flush = pipeline.SendAndFlushAsync(Payload(10), cancellationToken: cancellation.Token);
        await channel.SendEntered.WaitAsync(TimeSpan.FromSeconds(5));

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => flush);
        Assert.Equal(10, pipeline.PendingBytes); // the message is still owned by the send loop, not leaked half-way

        channel.ReleaseSends();
        await AssertAccountingReturnsToZeroAsync(pipeline);
        Assert.Equal(1, pipeline.SentCount);

        await pipeline.SendAndFlushAsync(Payload(5)); // a cancelled flush wait does not poison the pipeline
        Assert.Equal(2, pipeline.SentCount);
        await AssertAccountingReturnsToZeroAsync(pipeline);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail("The condition was not satisfied in time.");
            }

            await Task.Delay(10);
        }
    }
}
