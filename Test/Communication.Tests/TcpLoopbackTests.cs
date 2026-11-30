using System.Diagnostics;
using System.Net;
using Communication.Network.TCP;
using TcpClient = System.Net.Sockets.TcpClient;
using Communication.Shared.Channels;
using Communication.Shared.Connection;
using Communication.Shared.Messages;
using Communication.Shared.Sessions;
using Xunit;

namespace Communication.Tests;

/// <summary>Classes using real sockets and timing deadlines run in one collection to avoid parallel-run interference (deterministic tests).</summary>
[Collection("network-loopback")]
public class TcpLoopbackTests
{
    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        DateTime deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The condition was not satisfied in time.");
            }

            await Task.Delay(10);
        }
    }

    /// <summary>
    /// A connection accepted with no <c>Accepted</c> subscriber is disposed so it cannot leak, and the drop
    /// leaves one throttled Trace line — without it an operator sees "clients connect, then nothing":
    /// the throwing-subscriber path already traced, this one was silent.
    /// </summary>
    [Fact]
    public async Task NoSubscriber_DisposesTheConnection_AndTracesTheDrop()
    {
        TraceCapture capture = new();
        Trace.Listeners.Add(capture); // global listener — removed in finally
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(); // no Accepted subscriber on purpose
            int port = ((IPEndPoint)listener.LocalEndpoint!).Port;

            var connector = new TcpConnector();
            Assert.True(await connector.ConnectAsync("127.0.0.1", port));

            await WaitUntilAsync(() => capture.Messages.Any(m => m.Contains("no Accepted subscriber", StringComparison.Ordinal)));
            Assert.Contains(capture.Messages, m => m.Contains("no Accepted subscriber", StringComparison.Ordinal));
            connector.Channel?.Dispose();
        }
        finally
        {
            Trace.Listeners.Remove(capture);
        }
    }

    private sealed class EchoHandler : MessageHandler
    {
        private readonly List<object> _received = new();

        public EchoHandler(ISession session)
            : base(session)
        {
            Register<string>(OnMessage);
        }

        public int ReceivedCount
        {
            get
            {
                lock (_received)
                {
                    return _received.Count;
                }
            }
        }

        /// <summary>Received snapshot — for content verification (same pattern as the RUDP twin).</summary>
        public IReadOnlyList<object> Messages
        {
            get
            {
                lock (_received)
                {
                    return _received.ToList();
                }
            }
        }

        private void OnMessage(string message)
        {
            lock (_received)
            {
                _received.Add(message);
            }

            if (message == "ping")
            {
                _ = Session.SendAsync("pong"); // echo
            }
        }
    }

    [Fact]
    public async Task Connect_SendEcho_Disconnect_RaisesReasons()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);

        TcpSession? serverSession = null;
        EchoHandler? serverHandler = null;
        listener.Accepted += channel =>
            serverSession = new TcpSession(channel, new StringConverter(), session =>
            {
                serverHandler = new EchoHandler(session);
                return serverHandler;
            });
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;

        var connector = new TcpConnector();
        bool connected = await connector.ConnectAsync("127.0.0.1", port);
        Assert.True(connected);

        EchoHandler? clientHandler = null;
        using var clientSession = new TcpSession(connector.Channel!, new StringConverter(), session =>
        {
            clientHandler = new EchoHandler(session);
            return clientHandler;
        });

        await clientSession.SendAndFlushAsync("ping");

        await WaitUntilAsync(() => serverHandler?.ReceivedCount == 1); // server received
        Assert.Equal("ping", Assert.IsType<string>(serverHandler!.Messages[0])); // content too — a count alone would miss corruption/misdelivery (strengthened)
        await WaitUntilAsync(() => clientHandler?.ReceivedCount == 1); // echo round-trip
        Assert.Equal("pong", Assert.IsType<string>(clientHandler!.Messages[0]));

        DisconnectReason? clientReason = null;
        DisconnectReason? serverReason = null;
        clientSession.Disconnected += (_, e) => clientReason = e.Reason;
        serverSession!.Disconnected += (_, e) => serverReason = e.Reason;

        clientSession.Disconnect();

        await WaitUntilAsync(() => clientReason != null && serverReason != null);
        Assert.Equal(DisconnectReason.Local, clientReason);
        Assert.Equal(DisconnectReason.Remote, serverReason);
    }

    [Fact]
    public async Task Connect_WithKeepAliveOptions_RoundTrips()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);

        EchoHandler? serverHandler = null;
        listener.Accepted += channel =>
            _ = new TcpSession(channel, new StringConverter(), session =>
            {
                serverHandler = new EchoHandler(session);
                return serverHandler;
            });
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;

        var connector = new TcpConnector();
        var options = new TcpTransportOptions
        {
            KeepAlive = new SocketKeepAliveOptions
            {
                Enabled = true,
                IdleTime = TimeSpan.FromSeconds(30),
                Interval = TimeSpan.FromSeconds(5),
            },
        };

        bool connected = await connector.ConnectAsync("127.0.0.1", port, options);
        Assert.True(connected);
        // Wire it up — if KeepAliveApplicator.Apply were dropped (undetectable by unit tests
        // alone), this catches it (strengthened).
        Assert.Equal(1, (int)((StreamByteChannel)connector.Channel!).Socket.GetSocketOption(
            System.Net.Sockets.SocketOptionLevel.Socket, System.Net.Sockets.SocketOptionName.KeepAlive)!);

        using var clientSession = new TcpSession(connector.Channel!, new StringConverter(), session => new EchoHandler(session));
        await clientSession.SendAndFlushAsync("keep-alive-check");

        await WaitUntilAsync(() => serverHandler?.ReceivedCount == 1);
    }

    [Fact]
    public async Task Connect_NoDelay_DefaultTrue_AndHonorsExplicitFalse()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);

        var accepted = new List<IByteChannel>();
        listener.Accepted += channel =>
        {
            lock (accepted)
            {
                accepted.Add(channel);
            }
        };
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;

        // No options → the default NoDelay (true) applies to both the connecting and accepted sockets.
        var connector = new TcpConnector();
        Assert.True(await connector.ConnectAsync("127.0.0.1", port));
        await WaitUntilAsync(() => accepted.Count == 1);

        Assert.True(((StreamByteChannel)connector.Channel!).Socket.NoDelay);
        lock (accepted)
        {
            Assert.True(((StreamByteChannel)accepted[0]).Socket.NoDelay);
        }

        // Explicit false → Nagle stays (OS setting).
        var nagleConnector = new TcpConnector();
        Assert.True(await nagleConnector.ConnectAsync("127.0.0.1", port, new TcpTransportOptions { NoDelay = false }));
        Assert.False(((StreamByteChannel)nagleConnector.Channel!).Socket.NoDelay);

        connector.Channel!.Dispose();
        nagleConnector.Channel!.Dispose();
        lock (accepted)
        {
            foreach (IByteChannel channel in accepted)
            {
                channel.Dispose();
            }
        }
    }

    [Fact]
    public async Task SubscribeAfterStart_ReceivesAcceptedChannels()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;

        // Subscribe after Start — reading the latest subscriber is what delivers the channel.
        IByteChannel? acceptedChannel = null;
        listener.Accepted += channel => acceptedChannel = channel;

        var connector = new TcpConnector();
        Assert.True(await connector.ConnectAsync("127.0.0.1", port));

        await WaitUntilAsync(() => acceptedChannel != null); // a stale-snapshot implementation would time out here

        connector.Channel!.Dispose();
        acceptedChannel!.Dispose();
    }

    /// <summary>
    /// The event is re-read on every accept, not cached on the first one: a subscriber that joins after
    /// an earlier accept still receives the next channel. A delegate cached on first use would never
    /// reach the late subscriber, so the wait below times out instead of passing.
    /// </summary>
    [Fact]
    public async Task SubscribeBetweenAccepts_NextAccept_ReachesLateSubscriber()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;

        var firstAccepted = new List<IByteChannel>();
        listener.Accepted += channel =>
        {
            lock (firstAccepted)
            {
                firstAccepted.Add(channel);
            }
        };

        var firstConnector = new TcpConnector();
        Assert.True(await firstConnector.ConnectAsync("127.0.0.1", port));
        await WaitUntilAsync(() => AcceptedCount(firstAccepted) == 1);

        // Join only after an accept has already happened, then take one more connection.
        IByteChannel? lateAccepted = null;
        listener.Accepted += channel => lateAccepted = channel;

        var secondConnector = new TcpConnector();
        Assert.True(await secondConnector.ConnectAsync("127.0.0.1", port));
        await WaitUntilAsync(() => lateAccepted != null); // a cached delegate would time out here

        firstConnector.Channel!.Dispose();
        secondConnector.Channel!.Dispose();
        lock (firstAccepted)
        {
            foreach (IByteChannel channel in firstAccepted)
            {
                channel.Dispose();
            }
        }
    }

    private static int AcceptedCount(List<IByteChannel> accepted)
    {
        lock (accepted)
        {
            return accepted.Count;
        }
    }

    [Fact]
    public async Task Connect_ToClosedPort_ReturnsFalse()
    {
        // Open an ephemeral port and close it to get a "nobody listening" port. If another
        // process grabs that port within the window and the connect succeeds (theoretically
        // possible), retry on a new port — a false verdict is only ever issued for a verified
        // empty port.
        for (int attempt = 0; attempt < 5; attempt++)
        {
            int closedPort;
            using (var placeholder = new TcpListener(IPAddress.Loopback, 0))
            {
                placeholder.Start();
                closedPort = ((IPEndPoint)placeholder.LocalEndpoint!).Port;
            } // Dispose closes the listener — connect immediately after to minimize the window.

            var connector = new TcpConnector();
            if (!await connector.ConnectAsync("127.0.0.1", closedPort))
            {
                Assert.Null(connector.Channel);
                return;
            }

            connector.Channel?.Dispose(); // extremely rare preemption — retry on another port.
        }

        Assert.Fail("Failed to secure an empty port after 5 consecutive preemptions");
    }

    /// <summary>
    /// Verifies that a failed retry leaves <c>Channel</c> null — in a reconnection loop (the
    /// standard commercial client pattern), an app keying off <c>Channel != null</c> would
    /// otherwise reuse a stale channel and cling to a dead connection, so at the moment of
    /// definitive failure it must be null (documented contract: "null on failure").
    /// </summary>
    [Fact]
    public async Task Connect_FailedRetry_ClearsStaleChannel()
    {
        var connector = new TcpConnector();

        // 1) Success — obtain a channel, then dispose it (the normal reconnection-loop flow).
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Accepted += channel => channel.Dispose(); // disposed immediately without a session (connect establishment only)
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint!).Port;

            Assert.True(await connector.ConnectAsync("127.0.0.1", port));
            Assert.NotNull(connector.Channel);
            connector.Channel!.Dispose();
        }

        // 2) A failing retry with the same connector — TEST-NET (non-routed reserved) address
        // + ConnectTimeout for a definitive failure.
        Assert.False(await connector.ConnectAsync("192.0.2.1", 9, new TcpTransportOptions { ConnectTimeout = 1000 }));
        Assert.Null(connector.Channel); // the previous connection's channel must not linger
    }

    [Fact]
    public async Task Connect_NullHost_ThrowsArgumentNullException()
    {
        // Argument validation throws rather than returning a quiet false — same contract as RudpConnector.
        var connector = new TcpConnector();
        await Assert.ThrowsAsync<ArgumentNullException>(() => connector.ConnectAsync(null!, 9));
        Assert.Null(connector.Channel);
    }

    [Fact]
    public async Task Connect_Cancelled_ThrowsOperationCanceled()
    {
        var connector = new TcpConnector();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => connector.ConnectAsync("127.0.0.1", 1, cancellationToken: cts.Token));
        Assert.Null(connector.Channel);
    }

    [Fact]
    public async Task MaxConnections_OverLimitConnection_IsRejectedImmediately()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);

        var accepted = new List<IByteChannel>();
        listener.Accepted += channel =>
        {
            lock (accepted)
            {
                accepted.Add(channel);
            }
        };
        listener.Start(new TcpTransportOptions { MaxConnections = 2 });
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;

        // Up to the cap (2), connections are accepted.
        using var c1 = new TcpClient();
        using var c2 = new TcpClient();
        await c1.ConnectAsync(IPAddress.Loopback, port);
        await c2.ConnectAsync(IPAddress.Loopback, port);
        await WaitUntilAsync(() =>
        {
            lock (accepted) return accepted.Count == 2;
        });
        Assert.Equal(2, listener.ActiveConnectionCount);

        // Over-cap connection — the server closes it right after accept (the read ends with 0).
        using var c3 = new TcpClient();
        await c3.ConnectAsync(IPAddress.Loopback, port);
        byte[] buffer = new byte[16];
        int read = await c3.GetStream().ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, read); // server-side close — connection rejected.
        Assert.Equal(2, listener.ActiveConnectionCount); // the cap count is unchanged.
        lock (accepted) Assert.Equal(2, accepted.Count); // rejected connections are never delivered to Accepted.

        // Slot reclaim — after a channel Dispose, accepts work again.
        lock (accepted) accepted[0].Dispose();
        await WaitUntilAsync(() => listener.ActiveConnectionCount == 1);

        using var c4 = new TcpClient();
        await c4.ConnectAsync(IPAddress.Loopback, port);
        await WaitUntilAsync(() =>
        {
            lock (accepted) return accepted.Count == 3;
        });
        Assert.Equal(2, listener.ActiveConnectionCount);

        lock (accepted)
        {
            foreach (IByteChannel channel in accepted)
            {
                channel.Dispose();
            }
        }
    }

    /// <summary>
    /// <c>ConnectTimeout</c> — makes the connect failure against an unresponsive (black-hole)
    /// host definitive within the configured time instead of the OS SYN-retry default (~21s on
    /// Windows). TEST-NET-1 (192.0.2.1) is documentation-only with no routing guarantee, so
    /// silence is assured.
    /// </summary>
    [Fact]
    public async Task ConnectTimeout_SilentHost_FailsFastWithinBound()
    {
        var connector = new TcpConnector();

        DateTime started = DateTime.UtcNow;
        bool ok = await connector.ConnectAsync("192.0.2.1", 9, new TcpTransportOptions { ConnectTimeout = 1000 })
            .WaitAsync(TimeSpan.FromSeconds(4));
        DateTime finished = DateTime.UtcNow;

        Assert.False(ok); // never connects to a silent host
        Assert.Null(connector.Channel);
        Assert.True(finished - started < TimeSpan.FromSeconds(2.5),
            $"Connect failure took {finished - started} to become definitive — ConnectTimeout not applied (OS default takes tens of seconds)");
    }

    /// <summary>The timeout must not affect the normal path (fast local connects).</summary>
    [Fact]
    public async Task ConnectTimeout_Set_DoesNotBreakFastLocalConnect()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;

        var connector = new TcpConnector();
        Assert.True(await connector.ConnectAsync("127.0.0.1", port, new TcpTransportOptions { ConnectTimeout = 5000 }));
        Assert.NotNull(connector.Channel);

        // The completed connect must release its timeout timer, not keep it armed for 5 s (COM-PERF-001).
        Assert.NotNull(connector.LastConnectTimeoutTask);
        Assert.True(connector.LastConnectTimeoutTask!.IsCanceled);

        connector.Channel!.Dispose();
    }

    /// <summary>
    /// Stopping the listener also stops the sessions it accepted (symmetric with RUDP): the app
    /// observes <c>Disconnected(Local)</c> instead of a session silently surviving its listener,
    /// and the cap count returns to zero (R24).
    /// </summary>
    [Fact]
    public async Task ListenerDispose_StopsAcceptedSessions()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);

        TcpSession? serverSession = null;
        var serverDisconnected = new TaskCompletionSource<DisconnectReason>(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.Accepted += channel =>
            serverSession = new TcpSession(channel, new StringConverter(), session =>
            {
                session.Disconnected += (_, e) => serverDisconnected.TrySetResult(e.Reason);
                return new EchoHandler(session);
            });
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint!).Port;

        var connector = new TcpConnector();
        Assert.True(await connector.ConnectAsync("127.0.0.1", port));
        using var clientSession = new TcpSession(connector.Channel!, new StringConverter(), session => new EchoHandler(session));

        // Round-trip first — both sides are demonstrably live before the listener goes away.
        await clientSession.SendAndFlushAsync("ping");
        await WaitUntilAsync(() => serverSession is { } s && s.IsConnected());
        Assert.Equal(1, listener.ActiveConnectionCount);

        listener.Dispose(); // the accepted session must end with Local, not survive silently

        DisconnectReason reason = await serverDisconnected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(DisconnectReason.Local, reason);
        Assert.False(serverSession!.IsConnected());
        Assert.Equal(0, listener.ActiveConnectionCount);
    }

    /// <summary>Stop then start resumes accepting on a fresh binding (listener reconfiguration lifecycle).</summary>
    [Fact]
    public async Task Restart_AfterStop_AcceptsOnNewPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);

        var accepted = new List<IByteChannel>();
        listener.Accepted += channel =>
        {
            lock (accepted)
            {
                accepted.Add(channel);
            }
        };

        try
        {
            listener.Start();
            int firstPort = ((IPEndPoint)listener.LocalEndpoint!).Port;
            Assert.True(firstPort > 0);

            using var c1 = new TcpClient();
            await c1.ConnectAsync(IPAddress.Loopback, firstPort);
            await WaitUntilAsync(() =>
            {
                lock (accepted) return accepted.Count == 1;
            });
            lock (accepted) accepted[0].Dispose();

            listener.Stop();
            listener.Start(); // restart — new binding.

            int secondPort = ((IPEndPoint)listener.LocalEndpoint!).Port;
            Assert.True(secondPort > 0);

            using var c2 = new TcpClient();
            await c2.ConnectAsync(IPAddress.Loopback, secondPort);
            await WaitUntilAsync(() =>
            {
                lock (accepted) return accepted.Count == 2;
            });
            Assert.True(listener.ActiveConnectionCount >= 1);
        }
        finally
        {
            lock (accepted)
            {
                foreach (IByteChannel channel in accepted)
                {
                    channel.Dispose();
                }
            }

            listener.Stop();
        }
    }
}
