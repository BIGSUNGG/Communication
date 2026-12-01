using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using Communication.Network.RUDP;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// Per-address connection ceiling (<c>RudpTransportOptions.MaxConnectionsPerIp</c>, R4): one host
/// cannot fill the global budget, the refusal is attributed to the per-address cap (not the global
/// one), and the booking is released when its peer leaves — otherwise a single address would stay
/// locked out for the host's lifetime.
/// Runs sequentially with the other network classes in one collection.
/// </summary>
[Collection("network-loopback")]
public class RudpPerIpCapTests
{
    private const string Loopback = "127.0.0.1";

    private static RudpTransportOptions PlainOptions()
        => new() { AllowInsecurePlaintextDefaults = true, DisconnectTimeout = 1000 };

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 15000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task PerAddressCap_RefusesASecondPeerFromTheSameAddress_AndFreesTheSlotOnDisconnect()
    {
        ConcurrentBag<string> rejectReasons = new();
        using MeterListener meter = new();
        meter.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "communication.connect.rejected") l.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == "reason") rejectReasons.Add(tag.Value?.ToString() ?? "?");
            }
        });
        meter.Start();

        using RudpListener listener = new(IPAddress.Loopback, 0);
        // The accepted channels are held for the test's duration: an unclaimed channel is disposed
        // by the listener, which would drop the peer and free the booking mid-test.
        ConcurrentQueue<Communication.Shared.Channels.IMessageChannel> accepted = new();
        listener.Accepted += accepted.Enqueue;
        listener.Start(new RudpTransportOptions { MaxConnectionsPerIp = 1, AllowInsecurePlaintextDefaults = true });
        int port = listener.LocalPort;

        RudpConnector first = new();
        Assert.True(await first.ConnectAsync(Loopback, port, PlainOptions()));
        await WaitUntilAsync(() => listener.ActiveConnectionCount == 1, 5000);

        RudpConnector second = new();
        bool secondConnected = await second.ConnectAsync(Loopback, port, PlainOptions());
        second.Channel?.Dispose();
        Assert.False(secondConnected, $"a second peer from the same address must be refused while the first holds its booking (active={listener.ActiveConnectionCount})");
        Assert.Contains("max_connections_per_ip", rejectReasons);

        // Releasing the booking is the risky half: a leak here would lock this address out for good.
        first.Channel?.Dispose();
        await WaitUntilAsync(() => listener.ActiveConnectionCount == 0, 15000);
        while (accepted.TryDequeue(out Communication.Shared.Channels.IMessageChannel? stale))
        {
            stale.Dispose();
        }

        RudpConnector third = new();
        Assert.True(await third.ConnectAsync(Loopback, port, PlainOptions()), "the address must be usable again after its peer disconnects");
        third.Channel?.Dispose();
        while (accepted.TryDequeue(out Communication.Shared.Channels.IMessageChannel? done))
        {
            done.Dispose();
        }
    }

    /// <summary>
    /// Attempt-rate axis (<c>RudpTransportOptions.ConnectionAttemptsPerSecond</c>): a second attempt
    /// from the same address inside the burst window is refused before a slot is booked. The rate is
    /// deliberately tiny (0.001/s → burst 1), so the refusal cannot depend on how fast the test runs;
    /// window recovery is pinned deterministically by <see cref="AttemptRateGateTests"/>.
    /// </summary>
    [Fact]
    public async Task AttemptRate_RefusesASecondAttemptFromTheSameAddress_WithoutBookingASlot()
    {
        ConcurrentBag<string> rejectReasons = new();
        using MeterListener meter = new();
        meter.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "communication.connect.rejected") l.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == "reason") rejectReasons.Add(tag.Value?.ToString() ?? "?");
            }
        });
        meter.Start();

        using RudpListener listener = new(IPAddress.Loopback, 0);
        ConcurrentQueue<Communication.Shared.Channels.IMessageChannel> accepted = new();
        listener.Accepted += accepted.Enqueue;
        listener.Start(new RudpTransportOptions
        {
            AllowInsecurePlaintextDefaults = true,
            ConnectionAttemptsPerSecond = 0.001,
        });
        int port = listener.LocalPort;

        RudpConnector first = new();
        Assert.True(await first.ConnectAsync(Loopback, port, PlainOptions()));
        await WaitUntilAsync(() => listener.ActiveConnectionCount == 1, 5000);

        RudpConnector second = new();
        RudpTransportOptions secondOptions = PlainOptions();
        secondOptions.ConnectTimeout = 300; // every retry is refused by the rate gate — do not wait 5s
        bool secondConnected = await second.ConnectAsync(Loopback, port, secondOptions);
        second.Channel?.Dispose();

        Assert.False(secondConnected, "the second attempt is inside the burst window, so it must be refused");
        Assert.Contains("rate_limited_per_ip", rejectReasons);
        Assert.Equal(1, listener.ActiveConnectionCount); // the refused attempt booked nothing

        first.Channel?.Dispose();
        while (accepted.TryDequeue(out Communication.Shared.Channels.IMessageChannel? done))
        {
            done.Dispose();
        }
    }

    [Fact]
    public async Task AttemptRate_AdmitsAgainAfterTheWindowElapses()
    {
        // One token per second, so the burst is a single attempt: the bucket is empty right after the
        // first connect and holds a whole token again once a second has passed. The window is the
        // contract the unit test drives with a fake clock; here it runs on the real clock, where the
        // only timing assumption is that Task.Delay never returns early.
        using RudpListener listener = new(IPAddress.Loopback, 0);
        ConcurrentQueue<Communication.Shared.Channels.IMessageChannel> accepted = new();
        listener.Accepted += accepted.Enqueue;
        listener.Start(new RudpTransportOptions
        {
            AllowInsecurePlaintextDefaults = true,
            ConnectionAttemptsPerSecond = 1,
        });
        int port = listener.LocalPort;

        RudpConnector first = new();
        Assert.True(await first.ConnectAsync(Loopback, port, PlainOptions()));
        await WaitUntilAsync(() => accepted.Count == 1, 5000);

        await Task.Delay(1200);

        RudpConnector second = new();
        Assert.True(
            await second.ConnectAsync(Loopback, port, PlainOptions()),
            "a token must have refilled once the one-second window elapsed, so the attempt is admitted");
        await WaitUntilAsync(() => accepted.Count == 2, 5000);
        Assert.Equal(2, accepted.Count);

        first.Channel?.Dispose();
        second.Channel?.Dispose();
        while (accepted.TryDequeue(out Communication.Shared.Channels.IMessageChannel? done))
        {
            done.Dispose();
        }
    }
}
