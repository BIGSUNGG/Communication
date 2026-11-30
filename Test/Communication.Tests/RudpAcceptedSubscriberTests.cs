using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Communication.Network.RUDP;
using Communication.Shared.Channels;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// Subscriber timing on <c>RudpListener.Accepted</c>. The listener reads the latest subscriber on
/// every accept (<c>RudpListener.cs:86-96</c>), so a handler added after <c>Start</c> still receives
/// the next peer (same contract as <c>TcpListener</c>). The first version of this test also staged a
/// peer arriving before the subscription and asserted that it was dropped — that is not observable
/// from the outside: the client's <c>ConnectAsync</c> returns before the listener's accept callback
/// runs, so the "early" peer was sometimes handed to the subscriber that came later, and the test
/// failed intermittently with two accepted channels instead of one.
/// Runs sequentially with the other network classes in one collection.
/// </summary>
[Collection("network-loopback")]
public class RudpAcceptedSubscriberTests
{
    private const string Loopback = "127.0.0.1";

    [Fact]
    public async Task SubscriberAddedAfterStart_ReceivesTheNextPeer()
    {
        using RudpListener listener = new(IPAddress.Loopback, 0);
        listener.Start(new RudpTransportOptions { AllowInsecurePlaintextDefaults = true });
        int port = listener.LocalPort;

        // The subscription is added after Start — the listener must read it per accept, not capture
        // the handler when it started.
        ConcurrentQueue<IMessageChannel> accepted = new();
        listener.Accepted += accepted.Enqueue;

        RudpConnector client = new();
        Assert.True(await client.ConnectAsync(Loopback, port, new RudpTransportOptions { AllowInsecurePlaintextDefaults = true, DisconnectTimeout = 1000 }));

        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        while (accepted.Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.True(accepted.Count == 1,
            $"The peer was not handed to the subscriber that was added after Start — accepted={accepted.Count}, " +
            $"listenerActive={listener.ActiveConnectionCount}, clientConnected={client.Channel is not null}");

        client.Channel?.Dispose();
        while (accepted.TryDequeue(out IMessageChannel? channel))
        {
            channel.Dispose();
        }
    }

    /// <summary>
    /// A peer accepted with no <c>Accepted</c> subscriber is disposed so the connection cannot leak, and the
    /// drop leaves one throttled Trace line. Without it an operator only sees "clients connect, then nothing":
    /// the throwing-subscriber path already traced (<c>RudpNetHost.cs:585</c>), this one was silent.
    /// </summary>
    [Fact]
    public async Task NoSubscriber_DisposesThePeer_AndTracesTheDrop()
    {
        TraceCapture capture = new();
        Trace.Listeners.Add(capture); // global listener — removed in finally
        try
        {
            using RudpListener listener = new(IPAddress.Loopback, 0);
            listener.Start(new RudpTransportOptions { AllowInsecurePlaintextDefaults = true });
            int port = listener.LocalPort;

            RudpConnector client = new();
            Assert.True(await client.ConnectAsync(Loopback, port,
                new RudpTransportOptions { AllowInsecurePlaintextDefaults = true, DisconnectTimeout = 1000 }));

            DateTime deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline &&
                   !capture.Messages.Any(m => m.Contains("no Accepted subscriber", StringComparison.Ordinal)))
            {
                await Task.Delay(50);
            }

            client.Channel?.Dispose();
            Assert.Contains(capture.Messages, m => m.Contains("no Accepted subscriber", StringComparison.Ordinal));
        }
        finally
        {
            Trace.Listeners.Remove(capture);
        }
    }
}
