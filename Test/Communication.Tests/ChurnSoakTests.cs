using System.Net;
using System.Net.Sockets;
using Communication.Network.TCP;
using Communication.Shared.Channels;
using Communication.Shared.Messages;
using Communication.Shared.Sessions;
using Xunit;
using TcpListener = Communication.Network.TCP.TcpListener;

namespace Communication.Tests;

/// <summary>
/// Connection-churn soak regression — verifies that listener slots recover to 0 every round
/// across repeated connect/round-trip/disconnect cycles (leak detector =
/// ActiveConnectionCount) and that per-round tag messages never mix across sessions
/// (integrity). The tightly-capped MaxConnections exposes cumulative races early (e.g.
/// probabilistic slot leaks) that one-shot tests miss.
/// </summary>
[Collection("network-loopback")]
public class ChurnSoakTests
{
    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The condition was not satisfied in time.");
            }

            await Task.Delay(10);
        }
    }

    private sealed class TagEchoHandler : MessageHandler
    {
        public TagEchoHandler(ISession session)
            : base(session)
        {
            Register<string>(m => _ = Session.SendAsync(m)); // echo — preserves the round tag
        }
    }

    private sealed class Collector : MessageHandler
    {
        private readonly List<string> _messages = new();

        public Collector(ISession session)
            : base(session)
        {
            Register<string>(m =>
            {
                lock (_messages)
                {
                    _messages.Add(m);
                }
            });
        }

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_messages)
                {
                    return _messages.ToList();
                }
            }
        }
    }

    [Fact]
    public async Task Tcp_Churn_SlotsRecoverEveryRound_AndTagsStayIntact()
    {
        const int rounds = 60;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Accepted += channel => _ = new TcpSession(channel, new StringConverter(), s => new TagEchoHandler(s));
        listener.Start(new TcpTransportOptions { MaxConnections = 8 }); // tight cap — fails early on a leak
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;

        for (int i = 0; i < rounds; i++)
        {
            var connector = new TcpConnector();
            Assert.True(await connector.ConnectAsync("127.0.0.1", port), $"Round {i} failed to connect");
            Collector? collector = null;
            using TcpSession session = new(connector.Channel!, new StringConverter(), s =>
            {
                collector = new Collector(s);
                return collector;
            });

            string tag = $"r{i}";
            await session.SendAndFlushAsync(tag);
            await WaitUntilAsync(() => collector!.Messages.Count > 0);
            Assert.Equal(new[] { tag }, collector!.Messages); // the tag alone — no mixing, no duplicates (what the name claims; strengthened)

            session.Dispose(); // local disconnect → server channel disposed → slot reclaimed
            await WaitUntilAsync(() => listener.ActiveConnectionCount == 0); // per-round leak assertion
        }

        Assert.Equal(0, listener.ActiveConnectionCount);
    }

    [Fact]
    public async Task Rudp_Churn_SlotsRecoverEveryRound_AndTagsStayIntact()
    {
        const int rounds = 40;
        using var listener = new Communication.Network.RUDP.RudpListener(IPAddress.Loopback, 0);
        listener.Accepted += channel => _ = new Communication.Network.RUDP.RudpSession(channel, new StringConverter(), s => new TagEchoHandler(s));
        listener.Start(new Communication.Network.RUDP.RudpTransportOptions { MaxConnections = 4, AllowInsecurePlaintextDefaults = true });
        int port = listener.LocalPort;

        for (int i = 0; i < rounds; i++)
        {
            var connector = new Communication.Network.RUDP.RudpConnector();
            Assert.True(await connector.ConnectAsync("127.0.0.1", port), $"Round {i} failed to connect");
            Collector? collector = null;
            using Communication.Network.RUDP.RudpSession session = new(
                connector.Channel!, new StringConverter(), s =>
                {
                    collector = new Collector(s);
                    return collector;
                });

            string tag = $"r{i}";
            await session.SendAndFlushAsync(tag);
            await WaitUntilAsync(() => collector!.Messages.Count > 0);
            Assert.Equal(new[] { tag }, collector!.Messages); // the tag alone — no mixing, no duplicates (what the name claims; strengthened)

            session.Dispose();
            await WaitUntilAsync(() => listener.ActiveConnectionCount == 0);
        }

        Assert.Equal(0, listener.ActiveConnectionCount);
    }

    /// <summary>
    /// Concurrent connect-storm regression — one wave opens 16 connections simultaneously;
    /// half drop immediately (half of those forced RST), half round-trip and clean up
    /// normally. Verifies per-wave full slot recovery, server survival after the storm, and
    /// rebinding the same port after the listener stops (if the server-first-closed socket
    /// lingers in TIME_WAIT, the OS may briefly refuse the rebind — retried within 15s).
    /// Concurrent RST churn probabilistically exposes the socket-option-apply race for
    /// connections killed right after accept (accept-loop survivability).
    /// </summary>
    [Fact]
    public async Task Tcp_ConnectStorm_MixedDrops_ServerSurvives_SlotsRecover_PortRebinds()
    {
        const int waves = 3;
        const int burst = 16; // equal to the cap — everything accepted, no rejection ambiguity
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Accepted += channel => _ = new TcpSession(channel, new StringConverter(), s => new TagEchoHandler(s));
        listener.Start(new TcpTransportOptions { MaxConnections = burst });
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;

        for (int wave = 0; wave < waves; wave++)
        {
            Task[] tasks = Enumerable.Range(0, burst).Select(i => RoundAsync(wave, i)).ToArray();
            await Task.WhenAll(tasks);
            await WaitUntilAsync(() => listener.ActiveConnectionCount == 0, 15000); // full recovery every wave
        }

        // Survival after the storm — the server must keep accepting and round-tripping
        await EchoRoundAsync("127.0.0.1", port, "alive", 10000);

        // Port reuse — stop the listener, rebind the same port, and round-trip. If the
        // server-first-closed socket lingers in TIME_WAIT, the OS may briefly refuse the
        // rebind (no SO_REUSEADDR) — retry within a 15s bound and fail definitively if it
        // can't be obtained.
        listener.Dispose();
        TcpListener rebinder = StartOnPortWithRetry(IPAddress.Loopback, port, new TcpTransportOptions(), 15000);
        try
        {
            await EchoRoundAsync("127.0.0.1", port, "rebind", 10000);
        }
        finally
        {
            rebinder.Dispose();
        }

        return;

        async Task RoundAsync(int wave, int i)
        {
            var connector = new TcpConnector();
            Assert.True(await connector.ConnectAsync("127.0.0.1", port), $"wave {wave} client {i} failed to connect");

            if ((wave + i) % 2 == 0)
            {
                // Immediate drop — even-indexed half RSTs (abortive), the other half a normal FIN
                if ((wave + i) % 4 == 0)
                {
                    ((StreamByteChannel)connector.Channel!).Socket.LingerState = new LingerOption(true, 0);
                }

                connector.Channel!.Dispose();
                return;
            }

            Collector? collector = null;
            using TcpSession session = new(connector.Channel!, new StringConverter(), s =>
            {
                collector = new Collector(s);
                return collector;
            });

            string tag = $"w{wave}c{i}";
            await session.SendAndFlushAsync(tag);
            await WaitUntilAsync(() => collector!.Messages.Count > 0);
            Assert.Equal(new[] { tag }, collector!.Messages); // no cross-session mixing
        }

        static async Task EchoRoundAsync(string host, int targetPort, string tag, int timeoutMs)
        {
            var connector = new TcpConnector();
            Assert.True(await connector.ConnectAsync(host, targetPort));
            Collector? collector = null;
            using TcpSession session = new(connector.Channel!, new StringConverter(), s =>
            {
                collector = new Collector(s);
                return collector;
            });
            await session.SendAndFlushAsync(tag);
            await WaitUntilAsync(() => collector!.Messages.Count > 0, timeoutMs);
            Assert.Equal(new[] { tag }, collector!.Messages);
        }

        static TcpListener StartOnPortWithRetry(IPAddress address, int port, TcpTransportOptions options, int timeoutMs)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (true)
            {
                var candidate = new TcpListener(address, port);
                candidate.Accepted += channel => _ = new TcpSession(channel, new StringConverter(), s => new TagEchoHandler(s));
                try
                {
                    candidate.Start(options);
                    return candidate;
                }
                catch (SocketException)
                {
                    candidate.Dispose();
                    if (DateTime.UtcNow > deadline)
                    {
                        throw new TimeoutException($"Rebinding port {port} did not succeed within {timeoutMs}ms (socket still held, e.g. TIME_WAIT).");
                    }

                    Thread.Sleep(200);
                }
            }
        }
    }

    /// <summary>
    /// RUDP concurrent connect storm + cap-rejection churn — concurrent requests (10) exceeding
    /// the cap (4) mix accepts, rejections, immediate drops, and round-trips. Every outcome must
    /// resolve clearly (no unanswered connects), slots must recover to 0 every wave, and the
    /// server must survive the storm and rebind the port.
    /// </summary>
    [Fact]
    public async Task Rudp_ConnectStorm_RejectionsAndChurn_SlotsRecover_PortRebinds()
    {
        const int waves = 3;
        const int burst = 10;
        const int cap = 4; // smaller than burst — forces the rejection path
        var listener = new Communication.Network.RUDP.RudpListener(IPAddress.Loopback, 0);
        listener.Accepted += channel => _ = new Communication.Network.RUDP.RudpSession(channel, new StringConverter(), s => new TagEchoHandler(s));
        listener.Start(new Communication.Network.RUDP.RudpTransportOptions { MaxConnections = cap, AllowInsecurePlaintextDefaults = true });
        int port = listener.LocalPort;

        int connected = 0;
        int rejected = 0;
        try
        {
            for (int wave = 0; wave < waves; wave++)
            {
                Task[] tasks = Enumerable.Range(0, burst).Select(i => RoundAsync(wave, i)).ToArray();
                await Task.WhenAll(tasks);
                await WaitUntilAsync(() => listener.ActiveConnectionCount == 0, 15000); // full recovery after mixed rejections and immediate drops
            }

            Assert.True(connected > 0, "No connection accepted during the storm — storm scenario broken");

            // Cap enforcement is asserted deterministically instead of relying on storm timing: hold
            // `cap` live sessions, then one more connect must be refused (the burst may finish too
            // fast to ever overlap the cap — that made this test flaky).
            var holders = new List<Communication.Network.RUDP.RudpConnector>();
            try
            {
                for (int i = 0; i < cap; i++)
                {
                    var holder = new Communication.Network.RUDP.RudpConnector();
                    // This test measures the cap, not dropout: on a loaded host a short keepalive would
                    // drop a holder mid-assert and make the overflow look acceptable.
                    Assert.True(await holder.ConnectAsync("127.0.0.1", port, new Communication.Network.RUDP.RudpTransportOptions { AllowInsecurePlaintextDefaults = true, DisconnectTimeout = 60_000 }));
                    holders.Add(holder);
                }

                await WaitUntilAsync(() => listener.ActiveConnectionCount == cap, 5000);

                var overflow = new Communication.Network.RUDP.RudpConnector();
                bool overflowConnected = await overflow.ConnectAsync("127.0.0.1", port, new Communication.Network.RUDP.RudpTransportOptions { AllowInsecurePlaintextDefaults = true, DisconnectTimeout = 1000 });
                overflow.Channel?.Dispose();
                Assert.False(overflowConnected, "the connection cap must refuse a peer beyond MaxConnections");

                Interlocked.Increment(ref rejected); // the deterministic refusal counts toward the storm contract
            }
            finally
            {
                foreach (Communication.Network.RUDP.RudpConnector holder in holders)
                {
                    holder.Channel?.Dispose();
                }
            }

            await WaitUntilAsync(() => listener.ActiveConnectionCount == 0, 15000);
            Assert.True(rejected > 0, "No connection rejected — cap enforcement never engaged");

            // Survival after the storm
            await EchoRoundAsync(port, "alive", 15000);
        }
        finally
        {
            listener.Stop();
        }

        // Port reuse — rebind the just-released port immediately and round-trip
        var rebinder = new Communication.Network.RUDP.RudpListener(IPAddress.Loopback, port);
        rebinder.Accepted += channel => _ = new Communication.Network.RUDP.RudpSession(channel, new StringConverter(), s => new TagEchoHandler(s));
        rebinder.Start(new Communication.Network.RUDP.RudpTransportOptions { AllowInsecurePlaintextDefaults = true });
        try
        {
            await EchoRoundAsync(port, "rebind", 15000);
        }
        finally
        {
            rebinder.Stop();
        }

        return;

        async Task RoundAsync(int wave, int i)
        {
            var connector = new Communication.Network.RUDP.RudpConnector();
            bool ok = await connector.ConnectAsync("127.0.0.1", port);
            if (!ok)
            {
                Interlocked.Increment(ref rejected); // over-cap rejection — a normal outcome mid-storm
                return;
            }

            Interlocked.Increment(ref connected);
            if ((wave + i) % 2 == 0)
            {
                connector.Channel!.Dispose(); // immediate drop — dispose the channel without a session
                return;
            }

            Collector? collector = null;
            using Communication.Network.RUDP.RudpSession session = new(
                connector.Channel!, new StringConverter(), s =>
                {
                    collector = new Collector(s);
                    return collector;
                });

            string tag = $"w{wave}c{i}";
            await session.SendAndFlushAsync(tag);
            await WaitUntilAsync(() => collector!.Messages.Count > 0);
            Assert.Equal(new[] { tag }, collector!.Messages);
        }

        static async Task EchoRoundAsync(int targetPort, string tag, int timeoutMs)
        {
            var connector = new Communication.Network.RUDP.RudpConnector();
            Assert.True(await connector.ConnectAsync("127.0.0.1", targetPort));
            Collector? collector = null;
            using Communication.Network.RUDP.RudpSession session = new(
                connector.Channel!, new StringConverter(), s =>
                {
                    collector = new Collector(s);
                    return collector;
                });
            await session.SendAndFlushAsync(tag);
            await WaitUntilAsync(() => collector!.Messages.Count > 0, timeoutMs);
            Assert.Equal(new[] { tag }, collector!.Messages);
        }
    }
}
