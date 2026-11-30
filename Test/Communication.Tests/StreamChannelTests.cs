using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Channels;
using Communication.Shared.Connection;
using Communication.Shared.Framing;
using Communication.Shared.Messages;
using Communication.Shared.Streaming;
using Communication.Network.TCP;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// Stream channel (COM-F08): length-prefixed frames marked with <see cref="LengthPrefixFramer.StreamFlag"/>,
/// multiplexed onto a byte-stream session, flow-controlled by a per-stream window, and completely invisible
/// when <see cref="MessageQueueOptions.Streams"/> is left unset.
/// </summary>
[Collection("network-loopback")]
public class StreamChannelTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static async Task WaitForAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        DateTime deadline = DateTime.UtcNow + (timeout ?? Timeout);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The condition was not satisfied in time.");
            }

            await Task.Delay(10);
        }
    }

    private static MessageQueueOptions Streamed(StreamOptions? streams = null)
        => new() { Streams = streams ?? new StreamOptions() };

    private static byte[] Flatten(FakeByteChannel channel) => channel.Writes.SelectMany(w => w).ToArray();

    /// <summary>Parses the length-prefixed frames a channel recorded (each stream frame is written whole).</summary>
    private static List<(int Length, bool Stream, byte[] Payload)> ParseFrames(IReadOnlyList<byte[]> writes)
    {
        List<(int, bool, byte[])> frames = new();
        byte[] all = writes.SelectMany(w => w).ToArray();
        int offset = 0;
        while (offset + LengthPrefixFramer.HeaderSize <= all.Length)
        {
            int header = BinaryPrimitives.ReadInt32LittleEndian(all.AsSpan(offset));
            bool stream = (header & LengthPrefixFramer.StreamFlag) != 0;
            int length = header & ~LengthPrefixFramer.FlagMask;
            byte[] payload = all.AsSpan(offset + LengthPrefixFramer.HeaderSize, length).ToArray();
            frames.Add((length, stream, payload));
            offset += LengthPrefixFramer.HeaderSize + length;
        }

        return frames;
    }

    private static byte[] StreamFrame(int op, bool opener, int streamId, int argument, ReadOnlySpan<byte> body)
    {
        byte[] frame = new byte[LengthPrefixFramer.HeaderSize + 10 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, (10 + body.Length) | LengthPrefixFramer.StreamFlag);
        frame[LengthPrefixFramer.HeaderSize] = (byte)op;
        frame[LengthPrefixFramer.HeaderSize + 1] = opener ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(LengthPrefixFramer.HeaderSize + 2), streamId);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(LengthPrefixFramer.HeaderSize + 6), argument);
        body.CopyTo(frame.AsSpan(LengthPrefixFramer.HeaderSize + 10));
        return frame;
    }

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

    /// <summary>Accepts inbound streams by recording them — the receive-side application in these tests.</summary>
    private sealed class StreamCollector
    {
        private readonly ConcurrentQueue<IStreamHandle> _opened = new();
        private readonly TaskCompletionSource<bool> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public StreamCollector(MessagePipeline pipeline)
        {
            pipeline.StreamOpened += (_, e) =>
            {
                _opened.Enqueue(e.Stream);
                _first.TrySetResult(true);
            };
        }

        public int Count => _opened.Count;

        public IReadOnlyList<IStreamHandle> Opened => _opened.ToArray();

        public Task First => _first.Task;

        public IStreamHandle Single()
        {
            IStreamHandle[] opened = _opened.ToArray();
            Assert.Single(opened);
            return opened[0];
        }
    }

    private static async Task<string> ReadToEndAsync(IStreamHandle handle)
    {
        using MemoryStream buffer = new();
        byte[] scratch = new byte[256];
        while (true)
        {
            int read = await handle.ReadAsync(scratch);
            if (read == 0)
            {
                return Encoding.UTF8.GetString(buffer.ToArray());
            }

            buffer.Write(scratch, 0, read);
        }
    }

    [Fact]
    public void Options_StreamingIsOffByDefault()
    {
        // Revert probe: the feature exists only when asked for — no default allocation, no default frame bit.
        Assert.Null(new MessageQueueOptions().Streams);
        Assert.Equal(256 * 1024, new StreamOptions().InitialWindowBytes);
        Assert.Null(new StreamOptions().AllowedRoutes);
        Assert.Equal(0x4000_0000, LengthPrefixFramer.StreamFlag);
        Assert.Equal(0, new StreamOptions().InitialWindowBytes & LengthPrefixFramer.StreamFlag);
    }

    [Fact]
    public async Task Default_MessageFrameBytesAreUnchangedByTheFeature()
    {
        // Revert probe: with streaming off the wire is byte-identical to the pre-feature format.
        FakeByteChannel channel = new();
        using MessagePipeline pipeline = new(channel, new StringConverter(), new RecordingHandler());
        pipeline.Start();

        await pipeline.SendAsync("hello");
        await WaitForAsync(() => Flatten(channel).Length == LengthPrefixFramer.HeaderSize + 5);

        byte[] expected = new byte[LengthPrefixFramer.HeaderSize + 5];
        BinaryPrimitives.WriteInt32LittleEndian(expected, 5);
        Encoding.UTF8.GetBytes("hello").CopyTo(expected.AsSpan(LengthPrefixFramer.HeaderSize));
        Assert.Equal(expected, Flatten(channel));

        await Assert.ThrowsAsync<NotSupportedException>(() => pipeline.OpenStreamAsync("chat"));
    }

    [Fact]
    public async Task StreamingEnabled_MessageFramesCarryNoStreamFlag()
    {
        Loopback loop = new();
        MessageQueueOptions options = Streamed();
        RecordingHandler received = new();
        using MessagePipeline sender = new(loop.Left, new StringConverter(), new RecordingHandler(), options);
        using MessagePipeline receiver = new(loop.Right, new StringConverter(), received, options);
        receiver.Start();
        sender.Start();

        await sender.SendAsync("hello");
        await WaitForAsync(() => received.Messages.Count == 1);

        Assert.Equal("hello", received.Messages[0]);
        List<(int Length, bool Stream, byte[] Payload)> frames = ParseFrames(loop.Left.Writes);
        Assert.All(frames, frame => Assert.False(frame.Stream, "a message frame must never claim the stream flag"));
    }

    [Fact]
    public async Task StreamingOff_InboundStreamFrameDisconnects()
    {
        FakeByteChannel channel = new();
        using MessagePipeline pipeline = new(channel, new StringConverter(), new RecordingHandler());
        TaskCompletionSource<(DisconnectReason Reason, Exception? Error)> disconnected =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        pipeline.Disconnected += (reason, error) => disconnected.TrySetResult((reason, error));
        pipeline.Start();

        channel.Feed(StreamFrame(op: 2, opener: true, streamId: 1, argument: 3, Encoding.UTF8.GetBytes("abc")));

        (DisconnectReason reason, Exception? error) = await disconnected.Task.WaitAsync(Timeout);
        Assert.Equal(DisconnectReason.Error, reason);
        Assert.IsType<InvalidDataException>(error);
    }

    [Fact]
    public async Task RoundTrip_OpensReadsAndHalfCloses()
    {
        Loopback loop = new();
        MessageQueueOptions options = Streamed();
        using MessagePipeline opener = new(loop.Left, new StringConverter(), new RecordingHandler(), options);
        using MessagePipeline accepter = new(loop.Right, new StringConverter(), new RecordingHandler(), options);
        StreamCollector collector = new(accepter);
        accepter.Start();
        opener.Start();

        using IStreamHandle outgoing = await opener.OpenStreamAsync("chat");
        await outgoing.WriteAsync(Encoding.UTF8.GetBytes("hello stream"));
        await outgoing.CompleteAsync();

        await collector.First.WaitAsync(Timeout);
        IStreamHandle incoming = collector.Single();
        Assert.Equal("chat", incoming.Route);
        Assert.Equal(outgoing.StreamId, incoming.StreamId);
        Assert.Equal("hello stream", await ReadToEndAsync(incoming));

        // The receive direction stays open after a half-close: the accepter answers and the opener reads it.
        await incoming.WriteAsync(Encoding.UTF8.GetBytes("reply"));
        await incoming.CompleteAsync();

        Assert.Equal("reply", await ReadToEndAsync(outgoing));
        await WaitForAsync(() => !incoming.IsOpen && !outgoing.IsOpen);
    }

    [Fact]
    public async Task Backpressure_SenderBlocksUntilTheReaderDrains()
    {
        Loopback loop = new();
        MessageQueueOptions options = Streamed(new StreamOptions { InitialWindowBytes = 16 });
        using MessagePipeline opener = new(loop.Left, new StringConverter(), new RecordingHandler(), options);
        using MessagePipeline accepter = new(loop.Right, new StringConverter(), new RecordingHandler(), options);
        StreamCollector collector = new(accepter);
        accepter.Start();
        opener.Start();

        using IStreamHandle outgoing = await opener.OpenStreamAsync("bulk");
        await collector.First.WaitAsync(Timeout);
        IStreamHandle incoming = collector.Single();

        Task write = outgoing.WriteAsync(new byte[48]).AsTask();
        await Task.Delay(150);

        // 48 bytes cannot fit a 16-byte window: the write waits instead of piling up in the receiver.
        Assert.False(write.IsCompleted, "the writer must block on the window, not buffer past it");

        byte[] scratch = new byte[64];
        int total = 0;
        while (total < 48)
        {
            int read = await incoming.ReadAsync(scratch).AsTask().WaitAsync(Timeout);
            Assert.True(read > 0);
            total += read;
        }

        await write.WaitAsync(Timeout);
        Assert.Equal(48, total);    }

    [Fact]
    public async Task Abort_ResetsThePeerStream()
    {
        Loopback loop = new();
        MessageQueueOptions options = Streamed();
        using MessagePipeline opener = new(loop.Left, new StringConverter(), new RecordingHandler(), options);
        using MessagePipeline accepter = new(loop.Right, new StringConverter(), new RecordingHandler(), options);
        StreamCollector collector = new(accepter);
        accepter.Start();
        opener.Start();

        IStreamHandle outgoing = await opener.OpenStreamAsync("chat");
        await collector.First.WaitAsync(Timeout);
        IStreamHandle incoming = collector.Single();

        outgoing.Abort();

        StreamAbortedException aborted = await Assert.ThrowsAsync<StreamAbortedException>(
            () => incoming.ReadAsync(new byte[8]).AsTask().WaitAsync(Timeout));
        Assert.Equal(StreamAbortReason.Aborted, aborted.Reason);
        Assert.False(incoming.IsOpen);
        Assert.False(outgoing.IsOpen);
    }

    [Fact]
    public async Task ManyConcurrentStreams_AllRoundTrip()
    {
        const int count = 8;
        Loopback loop = new();
        MessageQueueOptions options = Streamed(new StreamOptions { MaxConcurrentStreams = count + 4 });
        using MessagePipeline opener = new(loop.Left, new StringConverter(), new RecordingHandler(), options);
        using MessagePipeline accepter = new(loop.Right, new StringConverter(), new RecordingHandler(), options);
        StreamCollector collector = new(accepter);
        accepter.Start();
        opener.Start();

        ConcurrentDictionary<int, string> accepted = new();
        accepter.StreamOpened += (_, e) =>
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    accepted[e.Stream.StreamId] = await ReadToEndAsync(e.Stream);
                }
                catch (Exception error)
                {
                    accepted[e.Stream.StreamId] = "error: " + error.Message;
                }
            });
        };

        Task[] writers = Enumerable.Range(0, count).Select(async index =>
        {
            IStreamHandle stream = await opener.OpenStreamAsync("bulk");
            using (stream)
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes($"payload-{index}"));
                await stream.CompleteAsync();
            }
        }).ToArray();

        await Task.WhenAll(writers).WaitAsync(Timeout);
        await WaitForAsync(() => accepted.Count == count, TimeSpan.FromSeconds(20));

        for (int index = 0; index < count; index++)
        {
            Assert.Contains($"payload-{index}", accepted.Values);
        }
    }

    [Fact]
    public async Task MaxStreamBytes_OverLimitResetsFailClosed()
    {
        Loopback loop = new();
        MessageQueueOptions options = Streamed(new StreamOptions { MaxStreamBytes = 1024 });
        using MessagePipeline opener = new(loop.Left, new StringConverter(), new RecordingHandler(), options);
        using MessagePipeline accepter = new(loop.Right, new StringConverter(), new RecordingHandler(), options);
        StreamCollector collector = new(accepter);
        accepter.Start();
        opener.Start();

        using IStreamHandle outgoing = await opener.OpenStreamAsync("bulk");
        await collector.First.WaitAsync(Timeout);
        IStreamHandle incoming = collector.Single();

        // Both ends cap at 1KB: the second chunk trips the ceiling instead of truncating the payload.
        StreamAbortedException local = await Assert.ThrowsAsync<StreamAbortedException>(
            () => outgoing.WriteAsync(new byte[2048]).AsTask().WaitAsync(Timeout));
        Assert.Equal(StreamAbortReason.TooLarge, local.Reason);

        StreamAbortedException remote = await Assert.ThrowsAsync<StreamAbortedException>(
            () => incoming.ReadAsync(new byte[8]).AsTask().WaitAsync(Timeout));
        Assert.Equal(StreamAbortReason.TooLarge, remote.Reason);
    }

    [Fact]
    public async Task MaxTotalBytes_UnreadBytesAcrossStreams_TripTheAggregateCeiling()
    {
        Loopback loop = new();
        // Each stream may buffer 8KB; the connection as a whole may hold only 4KB of unread bytes.
        MessageQueueOptions options = Streamed(new StreamOptions
        {
            MaxStreamBytes = 8192,
            MaxTotalBytes = 4096,
            InitialWindowBytes = 8192,
        });
        using MessagePipeline opener = new(loop.Left, new StringConverter(), new RecordingHandler(), options);
        using MessagePipeline accepter = new(loop.Right, new StringConverter(), new RecordingHandler(), options);
        StreamCollector collector = new(accepter);
        accepter.Start();
        opener.Start();

        using IStreamHandle first = await opener.OpenStreamAsync("a");
        await collector.First.WaitAsync(Timeout);
        using IStreamHandle second = await opener.OpenStreamAsync("b");
        await WaitForAsync(() => collector.Count == 2);

        await first.WriteAsync(new byte[3000]).AsTask().WaitAsync(Timeout);   // unread, inside both ceilings

        // The second stream stays far below MaxStreamBytes; it is the connection-wide bound on unread
        // bytes — the number the docs promise a peer cannot exceed, whatever its window — that trips.
        Task append = second.WriteAsync(new byte[2000]).AsTask();
        await WaitForAsync(() => !second.IsOpen, TimeSpan.FromSeconds(5));
        StreamAbortedException aborted = await Assert.ThrowsAsync<StreamAbortedException>(
            () => second.WriteAsync(new byte[] { 1 }).AsTask().WaitAsync(Timeout));
        Assert.Equal(StreamAbortReason.TooLarge, aborted.Reason);
        Assert.True(first.IsOpen, "the aggregate ceiling resets the offending append, not its sibling stream");
        await append.ContinueWith(_ => { }, TaskScheduler.Default);
    }

    [Fact]
    public async Task MaxRouteLength_OverLongInboundRoute_IsResetWithoutReachingTheApplication()
    {
        FakeByteChannel channel = new();
        MessageQueueOptions options = Streamed(new StreamOptions { MaxRouteLength = 8 });
        RecordingHandler handler = new();
        using MessagePipeline pipeline = new(channel, new StringConverter(), handler, options);
        int opened = 0;
        pipeline.StreamOpened += (_, _) => Interlocked.Increment(ref opened);
        pipeline.Start();

        // A peer that skips its own client-side route check: 9 UTF-8 bytes against a ceiling of 8.
        channel.Feed(StreamFrame(op: 1, opener: true, streamId: 7, argument: 65536, Encoding.UTF8.GetBytes("ninebytes")));

        await WaitForAsync(() => ParseFrames(channel.Writes).Any(frame => frame.Stream && frame.Payload[0] == 4));
        (int Length, bool Stream, byte[] Payload) reset = ParseFrames(channel.Writes)
            .First(frame => frame.Stream && frame.Payload[0] == 4);
        Assert.Equal(7, BinaryPrimitives.ReadInt32LittleEndian(reset.Payload.AsSpan(2)));
        Assert.Equal(3, BinaryPrimitives.ReadInt32LittleEndian(reset.Payload.AsSpan(6)));   // RouteRejected
        // The length check runs before the route is decoded, so nothing is buffered or shown to the app.
        Assert.Equal(0, Volatile.Read(ref opened));

        // Refused per stream: the connection still carries ordinary messages.
        byte[] text = Encoding.UTF8.GetBytes("still here");
        byte[] message = new byte[LengthPrefixFramer.HeaderSize + text.Length];
        BinaryPrimitives.WriteInt32LittleEndian(message, text.Length);
        text.CopyTo(message.AsSpan(LengthPrefixFramer.HeaderSize));
        channel.Feed(message);
        await WaitForAsync(() => handler.Messages.Count == 1);
        Assert.Equal("still here", handler.Messages[0]);
    }

    [Fact]
    public async Task RouteWhitelist_RejectsUnlistedRoute()
    {
        Loopback loop = new();
        MessageQueueOptions options = Streamed(new StreamOptions { AllowedRoutes = new[] { "allowed" } });
        using MessagePipeline opener = new(loop.Left, new StringConverter(), new RecordingHandler(), options);
        using MessagePipeline accepter = new(loop.Right, new StringConverter(), new RecordingHandler(), options);
        StreamCollector collector = new(accepter);
        accepter.Start();
        opener.Start();

        IStreamHandle rejected = await opener.OpenStreamAsync("denied");
        StreamAbortedException aborted = await Assert.ThrowsAsync<StreamAbortedException>(
            () => rejected.WriteAsync(new byte[] { 1 }).AsTask().WaitAsync(Timeout));
        Assert.Equal(StreamAbortReason.RouteRejected, aborted.Reason);

        // The whitelist is enforced on the receiving side: the stream never reaches the application.
        await Task.Delay(100);
        Assert.Equal(0, collector.Count);
    }

    [Fact]
    public async Task IdMisuse_DataForUnknownStreamIsReset()
    {
        Loopback loop = new();
        MessageQueueOptions options = Streamed();
        using MessagePipeline opener = new(loop.Left, new StringConverter(), new RecordingHandler(), options);
        using MessagePipeline accepter = new(loop.Right, new StringConverter(), new RecordingHandler(), options);
        accepter.Start();
        opener.Start();

        using IStreamHandle outgoing = await opener.OpenStreamAsync("chat");

        // The peer claims a stream id in its own space that was never opened — a coordinate misuse. These
        // bytes go into the opener's channel, which is the side that must refuse them.
        loop.Left.Feed(StreamFrame(op: 2, opener: true, streamId: 999, argument: 3, Encoding.UTF8.GetBytes("abc")));

        await WaitForAsync(() => ParseFrames(loop.Left.Writes).Any(frame =>
            frame.Stream && frame.Payload.Length >= 10 && frame.Payload[0] == 4));

        (int Length, bool Stream, byte[] Payload) reset = ParseFrames(loop.Left.Writes)
            .First(frame => frame.Stream && frame.Payload[0] == 4);
        Assert.Equal(5, BinaryPrimitives.ReadInt32LittleEndian(reset.Payload.AsSpan(6)));   // ProtocolError
        Assert.Equal(999, BinaryPrimitives.ReadInt32LittleEndian(reset.Payload.AsSpan(2)));
        // The flag describes this reset's sender (us), who did not open stream 999 — mirroring the received
        // frame's flag filed the answer under the wrong side, so the peer never learned it was reset.
        Assert.Equal(0, reset.Payload[1]);

        // The real stream keeps working: misuse resets the offending coordinates, not the connection.
        await outgoing.WriteAsync(Encoding.UTF8.GetBytes("still alive"));
        Assert.True(outgoing.IsOpen);
    }

    [Fact]
    public async Task TooManyInboundStreams_ResetsWithTooManyStreams()
    {
        Loopback loop = new();
        MessageQueueOptions options = Streamed(new StreamOptions { MaxConcurrentStreams = 1 });
        using MessagePipeline opener = new(loop.Left, new StringConverter(), new RecordingHandler(), options);
        using MessagePipeline accepter = new(loop.Right, new StringConverter(), new RecordingHandler(), options);
        StreamCollector collector = new(accepter);
        accepter.Start();
        opener.Start();

        using IStreamHandle first = await opener.OpenStreamAsync("chat");
        await collector.First.WaitAsync(Timeout);

        IStreamHandle second = await opener.OpenStreamAsync("chat");
        await WaitForAsync(() => !second.IsOpen);
        StreamAbortedException aborted = await Assert.ThrowsAsync<StreamAbortedException>(
            () => second.WriteAsync(new byte[] { 1 }).AsTask().WaitAsync(Timeout));
        Assert.Equal(StreamAbortReason.TooManyStreams, aborted.Reason);
        Assert.True(first.IsOpen, "the accepted stream must be unaffected by the rejected one");
    }

    [Fact]
    public void MessageChannelPipeline_RejectsStreamingConfig()
    {
        // RUDP is message-oriented: there is no length prefix to carry the flag, so the feature fails
        // explicitly at construction instead of corrupting every payload.
        FakeMessageChannel channel = new();
        ArgumentException error = Assert.Throws<ArgumentException>(() =>
            new MessagePipeline(channel, new StringConverter(), new RecordingHandler(), Streamed()));
        Assert.Contains("RUDP", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Session_ForwardsOpenStreamAndStreamOpened()
    {
        Loopback loop = new();
        MessageQueueOptions options = Streamed();
        using TestSession client = new(loop.Left, new StringConverter(), new RecordingHandler(), options);
        using TestSession server = new(loop.Right, new StringConverter(), new RecordingHandler(), options);

        TaskCompletionSource<IStreamHandle> opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        server.StreamOpened += (_, e) => opened.TrySetResult(e.Stream);

        using IStreamHandle outgoing = await client.OpenStreamAsync("chat");
        await outgoing.WriteAsync(Encoding.UTF8.GetBytes("via session"));
        await outgoing.CompleteAsync();

        IStreamHandle incoming = await opened.Task.WaitAsync(Timeout);
        Assert.Equal("via session", await ReadToEndAsync(incoming));
    }

    [Fact]
    public async Task TcpTransport_StreamsOneMegabyteWhileMessagesStillWork()
    {
        // The real transport is the point: TCP is a byte stream, so a stream frame and a message frame share
        // one socket. 1MB crosses the 256KB default window four times, so the window grants must keep flowing.
        byte[] payload = new byte[1024 * 1024];
        for (int index = 0; index < payload.Length; index++)
        {
            payload[index] = (byte)(index % 251);
        }

        using TcpListener listener = new(System.Net.IPAddress.Loopback, 0);
        MessageQueueOptions options = Streamed();
        TcpSession? serverSession = null;
        RecordingHandler serverMessages = new();
        TaskCompletionSource<(long Bytes, ulong Hash)> received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.Accepted += channel =>
        {
            serverSession = new TcpSession(channel, new StringConverter(), _ => serverMessages, options);
            serverSession.StreamOpened += (_, e) => _ = Task.Run(async () =>
            {
                long total = 0;
                ulong hash = 14695981039346656037UL;
                byte[] buffer = new byte[16 * 1024];
                try
                {
                    while (true)
                    {
                        int read = await e.Stream.ReadAsync(buffer);
                        if (read == 0)
                        {
                            break;
                        }

                        for (int index = 0; index < read; index++)
                        {
                            hash = (hash ^ buffer[index]) * 1099511628211UL;
                        }

                        total += read;
                    }

                    await e.Stream.WriteAsync(Encoding.UTF8.GetBytes("done"));
                    await e.Stream.CompleteAsync();
                    received.TrySetResult((total, hash));
                }
                catch (Exception error)
                {
                    received.TrySetException(error);
                }
            });
        };
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint!).Port;

        TcpConnector connector = new();
        Assert.True(await connector.ConnectAsync("127.0.0.1", port));
        using TcpSession client = new(connector.Channel!, new StringConverter(), _ => new RecordingHandler(), options);

        using IStreamHandle stream = await client.OpenStreamAsync("bulk");
        await stream.WriteAsync(payload);
        await stream.CompleteAsync();

        (long bytes, ulong hash) = await received.Task.WaitAsync(TimeSpan.FromSeconds(30));
        ulong expected = 14695981039346656037UL;
        foreach (byte value in payload)
        {
            expected = (expected ^ value) * 1099511628211UL;
        }

        Assert.Equal(payload.Length, bytes);
        Assert.Equal(expected, hash);
        Assert.Equal("done", await ReadToEndAsync(stream));

        // Coexistence: an ordinary message still round-trips on the same connection after the stream closed.
        await client.SendAndFlushAsync("ping");
        await WaitForAsync(() => serverMessages.Messages.Count == 1);
        Assert.Equal("ping", serverMessages.Messages[0]);
    }

    [Fact]
    public async Task ReceiverLimit_ResetsTheOpenerWriteFailClosed()
    {
        Loopback loop = new();
        // The opener's own cap is the pipeline default, far above what it writes, so its accounting lets the
        // write through: only the peer's ceiling can stop it. That is the shape the review found stalling
        // silently — a fail-closed reset the opener never filed.
        MessageQueueOptions openerOptions = Streamed(new StreamOptions { MaxChunkBytes = 16 });
        MessageQueueOptions accepterOptions = Streamed(new StreamOptions { InitialWindowBytes = 64, MaxStreamBytes = 32 });
        using MessagePipeline opener = new(loop.Left, new StringConverter(), new RecordingHandler(), openerOptions);
        RecordingHandler accepterMessages = new();
        using MessagePipeline accepter = new(loop.Right, new StringConverter(), accepterMessages, accepterOptions);
        StreamCollector collector = new(accepter);
        accepter.Start();
        opener.Start();

        using IStreamHandle outgoing = await opener.OpenStreamAsync("bulk");
        await collector.First.WaitAsync(Timeout);
        IStreamHandle incoming = collector.Single();

        // Drain, so the window never trips before the size ceiling does.
        Task draining = Task.Run(async () =>
        {
            byte[] scratch = new byte[256];
            try
            {
                while (await incoming.ReadAsync(scratch) > 0)
                {
                }
            }
            catch (StreamAbortedException)
            {
            }
        });

        // Credit is only what the peer grants — 64 up front plus what it reads — and it stops granting once
        // the ceiling trips, so 256 bytes can never leave. The reset is what has to break the write.
        StreamAbortedException error = await Assert.ThrowsAsync<StreamAbortedException>(
            () => outgoing.WriteAsync(new byte[256]).AsTask().WaitAsync(Timeout));
        Assert.Equal(StreamAbortReason.TooLarge, error.Reason);
        Assert.False(outgoing.IsOpen);

        // The receiving application's stream is dead too — the reset was not a local bookkeeping event.
        await draining.WaitAsync(Timeout);
        Assert.False(incoming.IsOpen);

        // The stream died and the connection did not: the peer still answers messages.
        await opener.SendAndFlushAsync("ping");
        await WaitForAsync(() => accepterMessages.Messages.Count == 1);
        Assert.Equal("ping", accepterMessages.Messages[0]);
    }

    [Fact]
    public async Task CancelledWrite_KeepsTheCreditAndStaysWritable()
    {
        Loopback loop = new();
        // A 16-byte window makes one chunk equal to the whole allowance, so a write that burns credit without
        // putting bytes on the wire wedges the stream for good — exactly what the review measured.
        MessageQueueOptions options = Streamed(new StreamOptions { InitialWindowBytes = 16 });
        RecordingHandler accepterMessages = new();
        using MessagePipeline opener = new(loop.Left, new StringConverter(), new RecordingHandler(), options);
        using MessagePipeline accepter = new(loop.Right, new StringConverter(), accepterMessages, options);
        StreamCollector collector = new(accepter);
        accepter.Start();
        opener.Start();

        using IStreamHandle outgoing = await opener.OpenStreamAsync("bulk");
        await collector.First.WaitAsync(Timeout);
        IStreamHandle incoming = collector.Single();

        // Hold the shared wire gate: a message batch parks inside the channel write, so the stream frame can
        // only reach the gate and wait there.
        loop.Left.BlockWrites();
        await opener.SendAsync("occupy");
        await loop.Left.BlockedWriteEntered.WaitAsync(Timeout);

        byte[] payload = Encoding.UTF8.GetBytes("0123456789abcdef");
        using (CancellationTokenSource cancelled = new())
        {
            ValueTask writing = outgoing.WriteAsync(payload, cancelled.Token);
            await Task.Delay(200);
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writing.AsTask());
        }

        Assert.True(outgoing.IsOpen);
        loop.Left.ReleaseWrites();
        await WaitForAsync(() => accepterMessages.Messages.Count == 1);

        // Without the refund the window is gone (16 of 16 burned by the cancelled chunk) and this never returns.
        await outgoing.WriteAsync(payload).AsTask().WaitAsync(Timeout);

        byte[] scratch = new byte[payload.Length];
        Assert.Equal(payload.Length, await incoming.ReadAsync(scratch).AsTask().WaitAsync(Timeout));
        Assert.Equal(payload, scratch);
    }
}
