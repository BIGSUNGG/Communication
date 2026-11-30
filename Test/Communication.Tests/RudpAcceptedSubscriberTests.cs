using System.Collections.Concurrent;
using System.Net;
using Communication.Network.RUDP;
using Communication.Shared.Channels;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// Subscriber timing on <c>RudpListener.Accepted</c>. The listener reads the latest subscriber on
/// every accept (<c>RudpListener.cs:86-96</c>): a peer accepted while nobody subscribes is disposed
/// on the spot instead of accumulating against <c>MaxConnections</c>, and a handler added after
/// <c>Start</c> still receives the next peer. The client-visible symptom of the first case is a
/// connect that succeeds and then ends immediately.
/// Runs sequentially with the other network classes in one collection.
/// </summary>
[Collection("network-loopback")]
public class RudpAcceptedSubscriberTests
{
    private const string Loopback = "127.0.0.1";

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 15000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task SubscriberAddedAfterStart_ReceivesTheNextPeer()
    {
        using RudpListener listener = new(IPAddress.Loopback, 0);
        listener.Start(new RudpTransportOptions { AllowInsecurePlaintextDefaults = true });
        int port = listener.LocalPort;

        // A peer arriving before anyone subscribes: accepted, claimed by nobody, closed on the spot.
        RudpConnector early = new();
        await early.ConnectAsync(Loopback, port, new RudpTransportOptions { AllowInsecurePlaintextDefaults = true, DisconnectTimeout = 1000 });
        early.Channel?.Dispose();

        ConcurrentQueue<IMessageChannel> accepted = new();
        listener.Accepted += accepted.Enqueue;

        RudpConnector late = new();
        Assert.True(await late.ConnectAsync(Loopback, port, new RudpTransportOptions { AllowInsecurePlaintextDefaults = true, DisconnectTimeout = 1000 }));

        await WaitUntilAsync(() => accepted.Count == 1, 5000);
        Assert.Equal(1, accepted.Count);

        late.Channel?.Dispose();
        while (accepted.TryDequeue(out IMessageChannel? channel))
        {
            channel.Dispose();
        }
    }
}
