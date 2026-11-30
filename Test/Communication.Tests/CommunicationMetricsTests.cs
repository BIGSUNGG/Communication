using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Communication.Shared.Framing;
using Communication.Shared.Messages;
using Communication.Shared.Observability;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// Observability surface: the documented instrument names exist, and the pipeline's real traffic reaches them
/// (a dropped instrument or a disconnected counter fails these tests).
/// <para>
/// Other test classes run in parallel in the same process, so every assertion filters measurements by a label
/// unique to this test instead of summing the whole meter.
/// </para>
/// </summary>
public class CommunicationMetricsTests
{
    private static readonly string[] DocumentedInstruments =
    {
        "communication.messages.sent",
        "communication.messages.received",
        "communication.messages.send_failed",
        "communication.messages.dropped",
        "communication.rate_limit.rejected",
        "communication.payload.bytes_sent",
        "communication.payload.bytes_received",
        "communication.connect.attempts",
        "communication.connect.rejected",
        "communication.reconnect.blocked",
        "communication.reconnect.circuit_opened",
        "communication.handshakes.failed",
        "communication.sessions.active",
        "communication.queue.pending_messages",
        "communication.queue.pending_bytes",
        "communication.handshake.duration",
        "communication.send.duration",
    };

    /// <summary>A label no other test produces, so parallel tests cannot pollute the assertion.</summary>
    private static string NewLabel() => "test-" + Guid.NewGuid().ToString("N");

    /// <summary>Captures every measurement of the "Communication" meter, tags included.</summary>
    private sealed class MetricCollector : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentQueue<MetricSample> _samples = new();

        public MetricCollector()
        {
            _ = CommunicationMetrics.ActivitySource; // force the meter's static initialization before Start
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == CommunicationMetrics.Name)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
                _samples.Enqueue(new MetricSample(instrument.Name, value, ToDictionary(tags))));
            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
                _samples.Enqueue(new MetricSample(instrument.Name, value, ToDictionary(tags))));
            _listener.Start();
        }

        public double Sum(string name, string? transport = null, string? tag = null, string? tagValue = null) =>
            Matches(name, transport, tag, tagValue).Sum(s => s.Value);

        public bool Any(string name, string transport, string tag, string tagValue) =>
            Matches(name, transport, tag, tagValue).Any();

        public void Dispose() => _listener.Dispose();

        private IEnumerable<MetricSample> Matches(string name, string? transport, string? tag, string? tagValue) =>
            _samples
                .Where(s => s.Name == name)
                .Where(s => transport is null || (s.Tags.TryGetValue("transport", out string? value) && value == transport))
                .Where(s => tag is null || (s.Tags.TryGetValue(tag, out string? value) && value == tagValue));

        private static IReadOnlyDictionary<string, string> ToDictionary(ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var dictionary = new Dictionary<string, string>(tags.Length, StringComparer.Ordinal);
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                dictionary[tag.Key] = tag.Value?.ToString() ?? string.Empty;
            }

            return dictionary;
        }

        private readonly struct MetricSample
        {
            public MetricSample(string name, double value, IReadOnlyDictionary<string, string> tags)
            {
                Name = name;
                Value = value;
                Tags = tags;
            }

            public string Name { get; }

            public double Value { get; }

            public IReadOnlyDictionary<string, string> Tags { get; }
        }
    }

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

    private static void FeedFrame(FakeByteChannel channel, string message)
    {
        byte[] payload = Encoding.UTF8.GetBytes(message);
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        channel.Feed(header);
        channel.Feed(payload);
    }

    [Fact]
    public void MeterAndActivitySource_AreTheDocumentedSingleton()
    {
        Assert.Equal("Communication", CommunicationMetrics.Name);
        Assert.Equal("Communication", CommunicationMetrics.ActivitySource.Name);
    }

    [Fact]
    public void EveryDocumentedInstrument_IsPublished()
    {
        _ = CommunicationMetrics.ActivitySource;
        var published = new List<string>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, _) =>
            {
                if (instrument.Meter.Name == CommunicationMetrics.Name)
                {
                    lock (published)
                    {
                        published.Add(instrument.Name);
                    }
                }
            },
        };
        listener.Start();

        foreach (string name in DocumentedInstruments)
        {
            Assert.Contains(name, published);
        }
    }

    [Fact]
    public async Task Send_CountsMessagesAndPayloadBytes()
    {
        string transport = NewLabel();
        using var collector = new MetricCollector();
        var channel = new FakeByteChannel();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), new RecordingHandler()) { Transport = transport };
        pipeline.Start();

        await pipeline.SendAndFlushAsync("hello");
        await WaitForAsync(() => collector.Sum("communication.messages.sent", transport) >= 1);

        Assert.Equal(1, collector.Sum("communication.messages.sent", transport));
        Assert.Equal(5, collector.Sum("communication.payload.bytes_sent", transport)); // payload only — no frame header
    }

    [Fact]
    public async Task Receive_CountsMessagesAndPayloadBytes()
    {
        string transport = NewLabel();
        using var collector = new MetricCollector();
        var channel = new FakeByteChannel();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), new RecordingHandler()) { Transport = transport };
        pipeline.Start();

        FeedFrame(channel, "hello");
        await WaitForAsync(() => collector.Sum("communication.messages.received", transport) >= 1);

        Assert.Equal(1, collector.Sum("communication.messages.received", transport));
        Assert.Equal(5, collector.Sum("communication.payload.bytes_received", transport));
    }

    [Fact]
    public async Task SendFailure_CountsSendFailed()
    {
        string transport = NewLabel();
        using var collector = new MetricCollector();
        var channel = new FakeMessageChannel();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), new RecordingHandler()) { Transport = transport };
        pipeline.Start();
        channel.FailSend(new SendRejectedException("transport refused"));

        await pipeline.SendAsync("hello");
        await WaitForAsync(() => collector.Sum("communication.messages.send_failed", transport) >= 1);

        Assert.Equal(1, collector.Sum("communication.messages.send_failed", transport));
        Assert.Equal(1, pipeline.SendFailedCount);
    }

    [Fact]
    public async Task DroppedMessage_RecordsTheReason()
    {
        string transport = NewLabel();
        using var collector = new MetricCollector();
        var channel = new FakeMessageChannel();
        using var pipeline = new MessagePipeline(channel, new SelectiveThrowingDeserializer("boom"), new RecordingHandler()) { Transport = transport };
        pipeline.Start();

        channel.RaiseReceived(Encoding.UTF8.GetBytes("boom"));
        await WaitForAsync(() => collector.Sum("communication.messages.dropped", transport) >= 1);

        Assert.True(collector.Any("communication.messages.dropped", transport, "reason", "deserialize"));
        Assert.Equal(1, pipeline.DroppedCount);
    }

    [Fact]
    public async Task ByteChannel_OverLimitFrame_RecordsFrameTooLargeReason()
    {
        string transport = NewLabel();
        using var collector = new MetricCollector();
        var channel = new FakeByteChannel();
        var options = new MessageQueueOptions { MaxFrameLength = 64 };
        using var pipeline = new MessagePipeline(channel, new StringConverter(), new RecordingHandler(), options) { Transport = transport };
        pipeline.Start();

        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, 65);
        channel.Feed(header);

        await WaitForAsync(() => collector.Any("communication.messages.dropped", transport, "reason", "frame_too_large"));
        Assert.Equal(1, pipeline.DroppedCount);
    }

    [Fact]
    public async Task ByteChannel_FlagsConflictFrame_RecordsStreamProtocolReason()
    {
        string transport = NewLabel();
        using var collector = new MetricCollector();
        var channel = new FakeByteChannel();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), new RecordingHandler()) { Transport = transport };
        pipeline.Start();

        // Both flags at once is a framing ambiguity, not a size problem — counting it as frame_too_large sent
        // operators hunting a limit that was never reached.
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, LengthPrefixFramer.CompressedFlag | LengthPrefixFramer.StreamFlag | 1);
        channel.Feed(header);

        await WaitForAsync(() => collector.Any("communication.messages.dropped", transport, "reason", "stream_protocol"));
        Assert.False(collector.Any("communication.messages.dropped", transport, "reason", "frame_too_large"));
        Assert.Equal(1, pipeline.DroppedCount);
    }

    [Fact]
    public async Task ByteChannel_ConverterFailure_RecordsDeserializeReason()
    {
        string transport = NewLabel();
        using var collector = new MetricCollector();
        var channel = new FakeByteChannel();
        using var pipeline = new MessagePipeline(channel, new SelectiveThrowingDeserializer("boom"), new RecordingHandler()) { Transport = transport };
        pipeline.Start();

        FeedFrame(channel, "boom");

        await WaitForAsync(() => collector.Any("communication.messages.dropped", transport, "reason", "deserialize"));
        Assert.Equal(1, pipeline.DroppedCount);
    }

    [Fact]
    public async Task SessionLifecycle_TracksTheActiveSessionsGauge()
    {
        string transport = NewLabel();
        using var collector = new MetricCollector();
        var session = new TestSession(new FakeByteChannel(), new StringConverter(), new RecordingHandler(), null, transport);

        await WaitForAsync(() => collector.Sum("communication.sessions.active", transport) == 1);

        session.Dispose();
        await WaitForAsync(() => collector.Sum("communication.sessions.active", transport) == 0);
    }

    [Fact]
    public async Task SendQueue_ReportsPendingMessages()
    {
        string transport = NewLabel();
        using var collector = new MetricCollector();
        var channel = new FakeByteChannel();
        channel.BlockWrites();
        using var pipeline = new MessagePipeline(channel, new StringConverter(), new RecordingHandler()) { Transport = transport };
        pipeline.Start();

        _ = pipeline.SendAsync("one");
        _ = pipeline.SendAsync("two");

        await WaitForAsync(() => collector.Sum("communication.queue.pending_messages", transport, "direction", "send") == 2);

        channel.ReleaseWrites();
        await WaitForAsync(() => pipeline.PendingMessages == 0);
        await WaitForAsync(() => collector.Sum("communication.queue.pending_messages", transport, "direction", "send") == 0);
    }

    [Fact]
    public void ConnectRejection_RecordsTransportAndReason()
    {
        using var collector = new MetricCollector();

        CommunicationMetrics.RecordConnectRejected("max_connections", CommunicationMetrics.TransportTcp);

        Assert.True(collector.Any("communication.connect.rejected", CommunicationMetrics.TransportTcp, "reason", "max_connections"));
    }

    [Fact]
    public void HandshakeTiming_IsRecordedWhenTheInstrumentIsConsumed()
    {
        string transport = NewLabel();
        using var collector = new MetricCollector();

        Assert.True(CommunicationMetrics.HandshakeTimingEnabled);
        CommunicationMetrics.RecordHandshakeDuration(12.5, transport);

        Assert.Equal(12.5, collector.Sum("communication.handshake.duration", transport));
    }
}
