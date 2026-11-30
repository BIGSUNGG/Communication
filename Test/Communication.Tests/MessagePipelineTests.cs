using System.Buffers.Binary;
using System.IO;
using System.Text;
using Communication.Shared.Channels;
using Communication.Shared.Connection;
using Communication.Shared.Messages;
using Xunit;

namespace Communication.Tests;

public class MessagePipelineTests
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

    [Fact]
    public async Task Send_WritesLengthPrefixedFrames()
    {
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler);
        pipeline.Start();

        await pipeline.SendAndFlushAsync("hello");

        byte[] written = Assert.Single(channel.Writes);
        Assert.Equal(5, BinaryPrimitives.ReadInt32LittleEndian(written));
        Assert.Equal("hello", Encoding.UTF8.GetString(written, 4, written.Length - 4));
    }

    /// <summary>
    /// An already-canceled token short-circuits the flush: the message never enters the send queue,
    /// so nothing reaches the wire and the caller gets a canceled task (no slot taken, no write).
    /// </summary>
    [Fact]
    public async Task SendAndFlush_PreCanceledToken_CanceledWithoutQueueing()
    {
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler);
        pipeline.Start();

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Task canceled = pipeline.SendAndFlushAsync("dropped", cancellationToken: cts.Token);

        Assert.True(canceled.IsCanceled); // canceled at return — nothing was awaited or enqueued
        OperationCanceledException thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        Assert.Equal(cts.Token, thrown.CancellationToken);

        // Deterministic queue proof: the next send is the first and only frame on the wire, so the
        // pre-canceled message left no queued item behind (no write, no occupied slot).
        await pipeline.SendAndFlushAsync("after").WaitAsync(TimeSpan.FromSeconds(5));
        byte[] written = Assert.Single(channel.Writes);
        Assert.Equal("after", Encoding.UTF8.GetString(written, 4, written.Length - 4));
    }

    [Fact]
    public async Task Send_CoalescesBatchIntoSingleWrite()
    {
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler);

        // Queue both messages before starting the loop so they drain in one batch.
        // SendAndFlush completion means the write completed, so counting Writes.Count after
        // completion is deterministic and race-free (strengthens partial-write regression detection).
        Task first = pipeline.SendAndFlushAsync("a");
        Task second = pipeline.SendAndFlushAsync("b");
        pipeline.Start();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));

        byte[] written = Assert.Single(channel.Writes); // both frames coalesced into one write
        Assert.Equal(4 + 1 + 4 + 1, written.Length);
    }

    [Fact]
    public async Task Backpressure_WaitsUntilSpaceFrees()
    {
        var channel = new FakeByteChannel();
        channel.BlockWrites();
        var handler = new RecordingHandler();
        var options = new MessageQueueOptions { MaxPendingMessages = 2 };
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler, options);
        pipeline.Start();

        Task t1 = pipeline.SendAsync("1");
        Task t2 = pipeline.SendAsync("2");
        await Task.WhenAll(t1, t2).WaitAsync(TimeSpan.FromSeconds(5)); // both entered the queue (2 slots)

        Task third = pipeline.SendAsync("3");
        await Assert.ThrowsAsync<TimeoutException>(() => third.WaitAsync(TimeSpan.FromMilliseconds(200)));

        channel.ReleaseWrites(); // wire completion → slots released
        await third.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task SendAfterDispose_Faults()
    {
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        var pipeline = new MessagePipeline(channel, new StringConverter(), handler);
        pipeline.Start();
        pipeline.Dispose();

        await Assert.ThrowsAsync<InvalidOperationException>(() => pipeline.SendAsync("x"));
    }

    [Fact]
    public async Task Receive_DispatchesMessages()
    {
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler);
        pipeline.Start();

        FeedFrame(channel, "one");
        FeedFrame(channel, "two");

        await WaitUntilAsync(() => handler.Messages.Count == 2);
        Assert.Equal(new object[] { "one", "two" }, handler.Messages);
    }

    [Fact]
    public async Task Receive_Eof_RaisesRemoteDisconnect()
    {
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler);

        DisconnectReason? reason = null;
        pipeline.Disconnected += (r, e) => reason = r;
        pipeline.Start();

        FeedFrame(channel, "last");
        channel.Complete();

        await WaitUntilAsync(() => reason != null);
        Assert.Equal(DisconnectReason.Remote, reason);
        await WaitUntilAsync(() => handler.Messages.Count == 1); // the message from just before the disconnect is still delivered
    }

    [Fact]
    public async Task ThrowingDisconnectedSubscriber_DoesNotBlockTeardown()
    {
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler);

        var notified = new List<string>();
        pipeline.Disconnected += (_, _) =>
        {
            notified.Add("thrower");
            throw new InvalidOperationException("a buggy subscriber");
        };
        pipeline.Disconnected += (_, _) => notified.Add("after");
        pipeline.Start();

        channel.Complete();

        await WaitUntilAsync(() => notified.Count == 2);
        Assert.Equal(new[] { "thrower", "after" }, notified);

        // The teardown behind the notification must still have run — before the fix the exception skipped
        // it and the pipeline kept accepting sends into a dead channel (COM-ARCH-014).
        var stopped = false;
        await WaitUntilAsync(() =>
        {
            try
            {
                pipeline.SendAsync("late").GetAwaiter().GetResult();
                return false;
            }
            catch (InvalidOperationException)
            {
                stopped = true;
                return true;
            }
        });
        Assert.True(stopped);
    }

    [Fact]
    public async Task Receive_CorruptFrame_RaisesErrorDisconnect()
    {
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler);

        DisconnectReason? reason = null;
        Exception? error = null;
        pipeline.Disconnected += (r, e) =>
        {
            reason = r;
            error = e;
        };
        pipeline.Start();

        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, 999); // huge length with no body
        channel.Feed(header);
        channel.Complete();

        await WaitUntilAsync(() => reason != null);
        Assert.Equal(DisconnectReason.Error, reason);
        Assert.NotNull(error);
    }

    [Fact]
    public async Task Receive_DeserializeFailure_RaisesErrorDisconnect()
    {
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new SelectiveThrowingDeserializer("bad"), handler);

        DisconnectReason? reason = null;
        Exception? error = null;
        pipeline.Disconnected += (r, e) =>
        {
            reason = r;
            error = e;
        };
        pipeline.Start();

        // Deserialization failure is a disconnect trigger, not an isolation case — fail-closed
        // contract (never keep a corrupted session alive).
        FeedFrame(channel, "bad");

        await WaitUntilAsync(() => reason != null);
        Assert.Equal(DisconnectReason.Error, reason);
        Assert.NotNull(error);
        Assert.Empty(handler.Messages); // the failed frame's message never reaches the handler
        Assert.Equal(1, pipeline.DroppedCount);
    }

    [Fact]
    public async Task MessageChannel_Receive_DeserializeFailure_RaisesErrorDisconnect()
    {
        var channel = new FakeMessageChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new SelectiveThrowingDeserializer("bad"), handler);

        DisconnectReason? reason = null;
        pipeline.Disconnected += (r, e) => reason = r;
        pipeline.Start();

        channel.RaiseReceived(Encoding.UTF8.GetBytes("bad"));

        await WaitUntilAsync(() => reason != null);
        Assert.Equal(DisconnectReason.Error, reason);
        Assert.Empty(handler.Messages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandlerException_IsIsolated_LoopContinues(bool inlineDispatch)
    {
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler(throwOn: "bad");
        var options = new MessageQueueOptions { InlineDispatch = inlineDispatch };
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler, options);
        pipeline.Start();

        FeedFrame(channel, "bad");
        FeedFrame(channel, "good");

        await WaitUntilAsync(() => handler.Messages.Count == 2);
        Assert.Equal(new object[] { "bad", "good" }, handler.Messages); // receiving continues after the exception
    }

    /// <summary>
    /// R35: the shutdown drain shares the dispatch loop's conversion, so a queued item is never
    /// handed to the handler as a raw wrapper — the round-2 regression where the two paths drifted
    /// lost the message and leaked the rental.
    /// </summary>
    [Fact]
    public async Task ShutdownDrain_NeverHandsTheRawWrapperToTheHandler()
    {
        var channel = new FakeMessageChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler);

        pipeline.Start();

        for (int i = 0; i < 20; i++)
        {
            channel.RaiseReceived(Encoding.UTF8.GetBytes("m" + i));
        }

        await Task.Delay(50);
        pipeline.Dispose(); // teardown drains whatever the worker has not consumed yet
        await Task.Delay(150);

        Assert.All(handler.Messages, m => Assert.IsType<string>(m)); // never the raw wrapper
        Assert.NotEmpty(handler.Messages); // the queued messages were converted, not dropped as wrappers
    }

    /// <summary>
    /// R36/R39: teardown never blocks on the dispatch worker. On RUDP the disconnect runs on the
    /// polling thread shared by every session, so waiting for a drained handler would stall the
    /// whole host. The documented contract is: Dispose returns immediately, and a handler that is
    /// already running finishes on its own thread.
    /// </summary>
    [Fact]
    public async Task Dispose_DoesNotBlockOnAnInFlightHandler()
    {
        var channel = new FakeMessageChannel();
        var gate = new SlowHandler();
        var pipeline = new MessagePipeline(channel, new StringConverter(), gate);
        pipeline.Start();

        channel.RaiseReceived(Encoding.UTF8.GetBytes("slow"));
        await WaitUntilAsync(() => gate.Entered == 1);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        pipeline.Dispose(); // must not wait for the handler
        stopwatch.Stop();

        Assert.True(stopwatch.ElapsedMilliseconds < 1000, $"teardown blocked {stopwatch.ElapsedMilliseconds}ms on the in-flight handler");
        gate.Release();
    }

    [Fact]
    public void Start_Twice_Throws()
    {
        var channel = new FakeByteChannel();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), new RecordingHandler());
        pipeline.Start();

        Assert.Throws<InvalidOperationException>(() => pipeline.Start());
    }

    [Fact]
    public async Task SerializeFailure_FaultsFlushOnly_PipelineStaysConnected()
    {
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new SelectiveThrowingConverter(throwOn: "bad"), handler);

        DisconnectReason? reason = null;
        pipeline.Disconnected += (r, e) => reason = r;
        pipeline.Start();

        // Serialization exception → only that item's flush faults; the connection stays up.
        await Assert.ThrowsAsync<InvalidOperationException>(() => pipeline.SendAndFlushAsync("bad"));

        await pipeline.SendAndFlushAsync("good"); // the next message sends normally

        // The absence of a disconnect is deterministic: the isolation decision is settled
        // synchronously before the fault is observed, and completing the "good" send is itself
        // proof the pipeline survived (it would fault if stopped). Apart from the dormant
        // receive loop, there is no async disconnect source.
        Assert.Null(reason); // serialization failure is not escalated to a disconnect
        byte[] write = Assert.Single(channel.Writes); // the failed item's bytes never hit the wire
        Assert.Equal("good", Encoding.UTF8.GetString(write.AsSpan(4))); // after the 4-byte length header
    }

    [Fact]
    public async Task SerializeFailure_MidBatch_RewindsOnlyFailedFrame()
    {
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new SelectiveThrowingConverter(throwOn: "bad"), handler);

        // Queue all three before Start so they drain as a single coalesced batch — "bad" fails
        // mid-batch (frameStart > 0).
        Task good = pipeline.SendAndFlushAsync("good");
        Task bad = pipeline.SendAndFlushAsync("bad");
        Task good2 = pipeline.SendAndFlushAsync("good2");
        pipeline.Start();

        await Assert.ThrowsAsync<InvalidOperationException>(() => bad.WaitAsync(TimeSpan.FromSeconds(5)));
        await Task.WhenAll(good, good2).WaitAsync(TimeSpan.FromSeconds(5)); // the surrounding items' flushes complete normally

        // Only the failed frame rewinds — the single write contains the frames around "bad",
        // in order, exactly.
        byte[] written = Assert.Single(channel.Writes);
        int firstLength = BinaryPrimitives.ReadInt32LittleEndian(written);
        Assert.Equal("good", Encoding.UTF8.GetString(written, 4, firstLength));
        int secondLength = BinaryPrimitives.ReadInt32LittleEndian(written.AsSpan(4 + firstLength));
        Assert.Equal("good2", Encoding.UTF8.GetString(written, 4 + firstLength + 4, secondLength));
    }

    [Fact]
    public async Task SendAndFlush_ByteChannel_AccountsBeforeCompletingFlush()
    {
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler);
        pipeline.Start();

        // Accounting must precede the flush notification: a caller resumed by SendAndFlushAsync has
        // already been told the message reached the wire, so SentCount must include it at that
        // moment. The seam observes the send loop at the instant of completion — no thread race.
        for (int expected = 1; expected <= 3; expected++)
        {
            long atFlush = -1;
            pipeline.BeforeFlushCompletes = () => atFlush = pipeline.SentCount;

            await pipeline.SendAndFlushAsync("m" + expected).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(expected, atFlush);
            Assert.Equal(expected, pipeline.SentCount);
        }
    }

    [Fact]
    public async Task SendAndFlush_MessageChannel_AccountsBeforeCompletingFlush()
    {
        var channel = new FakeMessageChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler);
        pipeline.Start();

        for (int expected = 1; expected <= 3; expected++)
        {
            long atFlush = -1;
            pipeline.BeforeFlushCompletes = () => atFlush = pipeline.SentCount;

            await pipeline.SendAndFlushAsync("m" + expected).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(expected, atFlush);
            Assert.Equal(expected, pipeline.SentCount);
        }
    }

    [Fact]
    public async Task SendAndFlush_Completes_WhenDisposedDuringChannelWrite()
    {
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler);
        channel.OnWrite = () => pipeline.Dispose(); // reproduces the Dispose race window: right after the write, before the slot release
        pipeline.Start();

        // Flush completes before the slot release, so the caller never hangs even if Dispose
        // disposes the slot.
        await pipeline.SendAndFlushAsync("hello").WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task SendAndFlush_MessageChannel_Completes_WhenDisposedDuringSend()
    {
        var channel = new FakeMessageChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler);
        channel.OnSend = () => pipeline.Dispose(); // reproduces the Dispose race window: right after the send, before the slot release
        pipeline.Start();

        await pipeline.SendAndFlushAsync("hello").WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task MessageChannel_SendChannelFailure_FaultsFlush_AndDisconnects()
    {
        var channel = new FakeMessageChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler);

        DisconnectReason? reason = null;
        Exception? error = null;
        pipeline.Disconnected += (r, e) =>
        {
            reason = r;
            error = e;
        };
        pipeline.Start();

        // A channel error (wire failure), unlike a serialization failure, is not an isolation
        // case — the flush ends with the original exception and the session disconnects with
        // Error (the ADR 0007 residual contract).
        var failure = new IOException("wire exploded");
        channel.FailSend(failure);

        await Assert.ThrowsAsync<IOException>(() => pipeline.SendAndFlushAsync("boom"));

        await WaitUntilAsync(() => reason != null);
        Assert.Equal(DisconnectReason.Error, reason);
        Assert.Same(failure, error); // the original exception is preserved
    }

    [Fact]
    public async Task Send_EmptyPayload_FaultsFlushOnly_PipelineStaysConnected()
    {
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new EmptyConverter(), handler);

        DisconnectReason? reason = null;
        pipeline.Disconnected += (r, e) => reason = r;
        pipeline.Start();

        await Assert.ThrowsAsync<ArgumentException>(() => pipeline.SendAndFlushAsync("x"));
        await Assert.ThrowsAsync<ArgumentException>(() => pipeline.SendAndFlushAsync("y")); // loop survival — the next item is processed too

        // Observing the second fault is deterministic proof the send loop passed both x and y —
        // a disconnect would have been notified synchronously before the flush fault. Apart
        // from the dormant receive loop, there is no async disconnect source.
        Assert.Null(reason);
        Assert.Empty(channel.Writes);
    }

    [Fact]
    public async Task SerializeFailure_ReleasesSlot_BackPressureNotShrunk()
    {
        var channel = new FakeByteChannel();
        var options = new MessageQueueOptions { MaxPendingMessages = 1 };
        using var pipeline = new MessagePipeline(channel, new SelectiveThrowingConverter(throwOn: "bad"), new RecordingHandler(), options);
        pipeline.Start();

        await Assert.ThrowsAsync<InvalidOperationException>(() => pipeline.SendAndFlushAsync("bad"));

        // The next enqueue completes only if the isolated item's slot was returned (timeout otherwise).
        Task second = pipeline.SendAsync("good");
        await WaitUntilAsync(() => second.IsCompleted);
    }

    [Fact]
    public async Task MessageChannel_SerializeFailure_FaultsFlushOnly_PipelineStaysConnected()
    {
        var channel = new FakeMessageChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new SelectiveThrowingConverter(throwOn: "bad"), handler);

        DisconnectReason? reason = null;
        pipeline.Disconnected += (r, e) => reason = r;
        pipeline.Start();

        await Assert.ThrowsAsync<InvalidOperationException>(() => pipeline.SendAndFlushAsync("bad"));

        await pipeline.SendAndFlushAsync("good");

        // Deterministic absence proof: completing the "good" send-and-flush = pipeline survival
        // (it would fault if stopped); the isolation decision is settled synchronously before
        // the fault is observed. Apart from the dormant receive callback, there is no async
        // disconnect source.
        Assert.Null(reason);
        (byte[] Payload, SendOptions? Options) sent = Assert.Single(channel.Sent);
        Assert.Equal("good", Encoding.UTF8.GetString(sent.Payload));
    }

    [Fact]
    public async Task MessageChannel_SendEmptyPayload_FaultsFlushOnly_PipelineStaysConnected()
    {
        var channel = new FakeMessageChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new EmptyConverter(), handler);

        DisconnectReason? reason = null;
        pipeline.Disconnected += (r, e) => reason = r;
        pipeline.Start();

        await Assert.ThrowsAsync<ArgumentException>(() => pipeline.SendAndFlushAsync("x"));
        await Assert.ThrowsAsync<ArgumentException>(() => pipeline.SendAndFlushAsync("y")); // loop survival.

        // Observing the second fault = deterministic proof the loop passed both items.
        Assert.Null(reason);
        Assert.Empty(channel.Sent); // empty payloads never reach the channel
    }

    [Fact]
    public async Task Dispose_WhileWriteGated_FaultsPendingFlush()
    {
        var channel = new FakeByteChannel();
        channel.BlockWrites();
        var handler = new RecordingHandler();
        var pipeline = new MessagePipeline(channel, new StringConverter(), handler);
        pipeline.Start();

        Task flush = pipeline.SendAndFlushAsync("x");
        await channel.WriteEntered.WaitAsync(TimeSpan.FromSeconds(5)); // the write is confirmed stuck on the gate
        pipeline.Dispose(); // Cancel → the write cancels and the whole batch's flush faults

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => flush);
    }

    [Fact]
    public async Task SendAndFlush_HonorsCancellationToken()
    {
        var channel = new FakeByteChannel();
        channel.BlockWrites();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler);
        pipeline.Start();

        using var cts = new CancellationTokenSource();
        Task flush = pipeline.SendAndFlushAsync("x", cancellationToken: cts.Token);
        await channel.WriteEntered.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => flush);
    }

    [Fact]
    public async Task SendAndFlush_PrecancelledToken_DoesNotEnqueue_ReturnsCanceled()
    {
        var channel = new FakeByteChannel();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), new RecordingHandler());
        pipeline.Start();

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Already-canceled token — returns canceled immediately, without enqueueing.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => pipeline.SendAndFlushAsync("x", cancellationToken: cts.Token));

        await Task.Delay(50); // if it had been enqueued, the send loop would have written it by now
        Assert.Empty(channel.Writes);

        // Nothing left in the queue — a later normal send is the only write on record.
        await pipeline.SendAndFlushAsync("y");
        byte[] write = Assert.Single(channel.Writes);
        Assert.Equal("y", Encoding.UTF8.GetString(write.AsSpan(4)));
    }

    [Fact]
    public async Task Receive_ZeroLengthFrame_RaisesErrorDisconnect()
    {
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler);

        DisconnectReason? reason = null;
        Exception? error = null;
        pipeline.Disconnected += (r, e) =>
        {
            reason = r;
            error = e;
        };
        pipeline.Start();

        channel.Feed(new byte[] { 0x00, 0x00, 0x00, 0x00 }); // zero-length frame = protocol violation

        await WaitUntilAsync(() => reason != null);
        Assert.Equal(DisconnectReason.Error, reason);
        Assert.IsType<InvalidDataException>(error);
        Assert.Equal(1, pipeline.DroppedCount); // a frame the reader rejected is a counted drop, like the message-channel path
    }

    [Fact]
    public async Task Disconnect_StopsStandalonePipeline_FurtherSendsFault()
    {
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler);

        DisconnectReason? reason = null;
        pipeline.Disconnected += (r, e) => reason = r;
        pipeline.Start();

        channel.Complete(); // remote EOF → the pipeline stops itself after notifying
        await WaitUntilAsync(() => reason != null);

        await WaitUntilAsync(() => pipeline.SendAsync("x").IsFaulted); // sends after stopping return faulted tasks
    }

    [Fact]
    public async Task MessageChannel_SendAndFlush_RoundTripsWithOptions()
    {
        var channel = new FakeMessageChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler);
        pipeline.Start();

        var options = new TestSendOptions();
        await pipeline.SendAndFlushAsync("hello", options);

        (byte[] Payload, SendOptions? Options) sent = Assert.Single(channel.Sent);
        Assert.Equal("hello", Encoding.UTF8.GetString(sent.Payload));
        Assert.Same(options, sent.Options); // the options reach the channel unchanged
    }

    [Fact]
    public async Task MessageChannel_SendFailure_RaisesErrorDisconnect()
    {
        var channel = new FakeMessageChannel();
        channel.FailSend(new IOException("channel down"));
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler);

        DisconnectReason? reason = null;
        pipeline.Disconnected += (r, e) => reason = r;
        pipeline.Start();

        await pipeline.SendAsync("x"); // fails in the send loop → Error disconnect

        await WaitUntilAsync(() => reason != null);
        Assert.Equal(DisconnectReason.Error, reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MessageChannel_Receive_Dispatches(bool inlineDispatch)
    {
        var channel = new FakeMessageChannel();
        var handler = new RecordingHandler();
        var options = new MessageQueueOptions { InlineDispatch = inlineDispatch };
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler, options);
        pipeline.Start();

        channel.RaiseReceived(Encoding.UTF8.GetBytes("one"));
        channel.RaiseReceived(Encoding.UTF8.GetBytes("two"));

        await WaitUntilAsync(() => handler.Messages.Count == 2);
        Assert.Equal(new object[] { "one", "two" }, handler.Messages);
    }

    [Fact]
    public async Task IdleTimeout_SilentConnection_DisconnectsWithTimeoutReason()
    {
        // Opt-in silent-connection reaping: the public contract is a Timeout disconnect the app
        // observes through the single Disconnected event, not a silent stall.
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        var options = new MessageQueueOptions { IdleTimeout = TimeSpan.FromMilliseconds(150) };
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler, options);

        DisconnectReason? reason = null;
        Exception? error = null;
        pipeline.Disconnected += (r, e) =>
        {
            reason = r;
            error = e;
        };
        pipeline.Start();

        await WaitUntilAsync(() => reason != null, TimeSpan.FromSeconds(3));

        Assert.Equal(DisconnectReason.Timeout, reason);
        Assert.NotNull(error);
        Assert.Empty(handler.Messages);
    }

    [Fact]
    public async Task DripFeed_SlowBytes_DisconnectsWithTimeoutReason()
    {
        // Even a drip feed (bytes trickling in forever) disconnects if the frame does not
        // complete within the deadline.
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        var options = new MessageQueueOptions { FrameTimeout = TimeSpan.FromMilliseconds(200) };
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler, options);

        DisconnectReason? reason = null;
        Exception? error = null;
        pipeline.Disconnected += (r, e) =>
        {
            reason = r;
            error = e;
        };
        pipeline.Start();

        // Declare an uncompletable frame, then drip one byte every 50ms.
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, 1000);
        channel.Feed(header);

        CancellationTokenSource dripStop = new();
        Task drip = Task.Run(async () =>
        {
            while (!dripStop.IsCancellationRequested)
            {
                channel.Feed(new byte[] { 0x01 });
                await Task.Delay(50);
            }
        });

        try
        {
            await WaitUntilAsync(() => reason != null, TimeSpan.FromSeconds(3));
            Assert.Equal(DisconnectReason.Timeout, reason);
            Assert.IsType<TimeoutException>(error);
        }
        finally
        {
            dripStop.Cancel();
            await drip.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Receive_OverDefaultMaxFrameLength_Disconnects()
    {
        // No options — the default cap (4MB) applies in the pipeline.
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler);

        DisconnectReason? reason = null;
        pipeline.Disconnected += (r, e) => reason = r;
        pipeline.Start();

        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, (4 * 1024 * 1024) + 1);
        channel.Feed(header);

        await WaitUntilAsync(() => reason != null);
        Assert.Equal(DisconnectReason.Error, reason);
    }

    [Fact]
    public async Task Receive_OverCustomMaxFrameLength_Disconnects()
    {
        // Frames over the custom cap are rejected and the session disconnects.
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        var options = new MessageQueueOptions { MaxFrameLength = 64 };
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler, options);

        DisconnectReason? reason = null;
        pipeline.Disconnected += (r, e) => reason = r;
        pipeline.Start();

        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, 65);
        channel.Feed(header);

        await WaitUntilAsync(() => reason != null);
        Assert.Equal(DisconnectReason.Error, reason);
        Assert.Equal(1, pipeline.DroppedCount); // the rejected over-limit frame is a counted drop, not just a disconnect
    }

    [Fact]
    public async Task Send_OverCustomMaxFrameLength_IsIsolated()
    {
        // Over-cap sends isolate only the item — the session survives and the next message is
        // delivered.
        var channel = new FakeByteChannel();
        var handler = new RecordingHandler();
        var options = new MessageQueueOptions { MaxFrameLength = 8 };
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler, options);
        pipeline.Start();

        await Assert.ThrowsAsync<ArgumentException>(
            () => pipeline.SendAndFlushAsync("0123456789AB")); // 12 bytes > cap 8

        await pipeline.SendAndFlushAsync("ok").WaitAsync(TimeSpan.FromSeconds(5));

        await WaitUntilAsync(() => channel.Writes.Count >= 1);
        byte[] written = Assert.Single(channel.Writes); // the isolated item never hit the wire
        Assert.Equal("ok", Encoding.UTF8.GetString(written, 4, written.Length - 4));
    }
}

/// <summary>R25/R5 pin: a transport refusal (peer queue saturated) isolates the message instead of killing the session.</summary>
public class MessagePipelineSendRejectionTests
{
    [Fact]
    public async Task SendAsync_TransportRefusal_IsolatesMessage_KeepsSessionAlive()
    {
        var channel = new FakeMessageChannel();
        var handler = new RecordingHandler();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler);

        int failures = 0;
        Exception? observed = null;
        pipeline.SendFailed += (_, e) =>
        {
            observed = e.Error;                       // set before the counter: the wait below exits on the counter
            Interlocked.Increment(ref failures);
        };

        int disconnects = 0;
        pipeline.Disconnected += (_, _) => Interlocked.Increment(ref disconnects);

        pipeline.Start();
        channel.FailSend(new SendRejectedException("peer queue saturated"));

        // Fire-and-forget: the refusal is isolated (SendFailed + counter) instead of faulting the
        // session. SendAndFlushAsync would surface the exception to the caller by design.
        await pipeline.SendAsync("refused");

        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (Interlocked.CompareExchange(ref failures, 0, 0) == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal(1, failures);
        Assert.IsType<SendRejectedException>(observed);
        Assert.Equal(0, disconnects);              // a slow peer must not be able to kill its own session
        Assert.Equal(1, pipeline.SendFailedCount);
        Assert.Equal(0, pipeline.SentCount);
    }
}

/// <summary>R6/N-6 pin: the dispatch queue is bounded by bytes, not only by message count.</summary>
public class MessagePipelineReceiveByteCeilingTests
{
    [Fact]
    public async Task Receive_BytesOverCeiling_DisconnectsWithFlowControl()
    {
        var channel = new FakeMessageChannel();
        var handler = new BlockingHandler();
        var options = new MessageQueueOptions { MaxPendingReceiveBytes = 64, MaxPendingMessages = 1_000 };
        using var pipeline = new MessagePipeline(channel, new StringConverter(), handler, options);

        var reasons = new List<DisconnectReason>();
        pipeline.Disconnected += (reason, _) =>
        {
            lock (reasons)
            {
                reasons.Add(reason);
            }
        };

        pipeline.Start();

        // The handler blocks on the first message, so the second payload stays queued and the
        // third must trip the byte ceiling.
        channel.RaiseReceived(Encoding.UTF8.GetBytes(new string('a', 40)));
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        channel.RaiseReceived(Encoding.UTF8.GetBytes(new string('b', 40)));
        await Task.Delay(50);
        channel.RaiseReceived(Encoding.UTF8.GetBytes(new string('c', 40)));

        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            lock (reasons)
            {
                if (reasons.Count > 0)
                {
                    break;
                }
            }

            Assert.True(DateTime.UtcNow < deadline, "The byte ceiling never disconnected the session");
            await Task.Delay(10);
        }

        lock (reasons)
        {
            Assert.Equal(DisconnectReason.FlowControl, reasons[0]);
        }

        Assert.True(pipeline.DroppedCount >= 1);
        handler.Release();
    }

    private sealed class BlockingHandler : IMessageHandler
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _gate = new(false);

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void HandleMessage(object message)
        {
            Started.TrySetResult();
            _gate.Wait(TimeSpan.FromSeconds(10));
        }

        public void Release() => _gate.Set();
    }
}
