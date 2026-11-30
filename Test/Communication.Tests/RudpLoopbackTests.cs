using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Communication.Network.RUDP;
using Communication.Shared.Channels;
using Communication.Shared.Connection;
using Communication.Shared.Messages;
using Communication.Shared.Sessions;
using Xunit;

namespace Communication.Tests;

/// <summary>Classes using real sockets and timing deadlines run in one collection to avoid parallel-run interference (deterministic tests).</summary>
[Collection("network-loopback")]
public class RudpLoopbackTests
{
    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 15000)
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

    /// <summary>
    /// Plaintext listener options with the insecure-defaults opt-in (R3). These tests exercise
    /// transport behavior, not the default-security guard — that guard is pinned separately by
    /// <see cref="Listener_PlaintextDefaultKey_Start_Throws"/>.
    /// </summary>
    private static RudpTransportOptions Plaintext() => new() { AllowInsecurePlaintextDefaults = true };

    /// <summary>
    /// R3 — a plaintext listener with the published default connection key refuses to start: the
    /// key validates any client, so the transport would hand attackers to the app as peers. The
    /// explicit opt-in starts normally, and a custom key is a valid escape hatch too (covered by
    /// <see cref="WrongKeyFlood_LeavesNoSlotResidue"/>).
    /// </summary>
    [Fact]
    public void Listener_PlaintextDefaultKey_Start_Throws()
    {
        using var listener = new RudpListener(IPAddress.Loopback, 0);

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => listener.Start());
        Assert.Contains("default connection key", error.Message);
        // Every escape hatch must be named, otherwise the message is not actionable.
        Assert.Contains(nameof(RudpTransportOptions.Tls), error.Message);
        Assert.Contains(nameof(RudpTransportOptions.ConnectionKey), error.Message);
        Assert.Contains(nameof(RudpTransportOptions.AllowInsecurePlaintextDefaults), error.Message);
        Assert.Equal(0, listener.LocalPort); // refused before binding — no port is left occupied

        using var optedIn = new RudpListener(IPAddress.Loopback, 0);
        optedIn.Start(new RudpTransportOptions { AllowInsecurePlaintextDefaults = true });
        Assert.True(optedIn.LocalPort > 0);
    }

    private sealed class CollectHandler : MessageHandler
    {
        private readonly List<object> _received = new();

        public CollectHandler(ISession session)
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
        }
    }

    /// <summary>Connect → bidirectional send/receive → disconnect cause (Local/Remote).</summary>
    [Fact]
    public async Task Connect_SendBothDirections_Disconnect_RaisesReasons()
    {
        using var listener = new RudpListener(IPAddress.Loopback, 0);

        RudpSession? serverSession = null;
        CollectHandler? serverHandler = null;
        listener.Accepted += channel =>
            serverSession = new RudpSession(channel, new StringConverter(), session =>
            {
                serverHandler = new CollectHandler(session);
                return serverHandler;
            });
        listener.Start(Plaintext());
        int port = listener.LocalPort;
        Assert.True(port > 0, "Port 0 binding must expose the actual port.");

        var connector = new RudpConnector();
        Assert.True(await connector.ConnectAsync("127.0.0.1", port));

        CollectHandler? clientHandler = null;
        using var clientSession = new RudpSession(connector.Channel!, new StringConverter(), session =>
        {
            clientHandler = new CollectHandler(session);
            return clientHandler;
        });

        await WaitUntilAsync(() => serverSession != null);

        await clientSession.SendAndFlushAsync("ping");
        await WaitUntilAsync(() => serverHandler?.ReceivedCount == 1);
        Assert.Equal("ping", serverHandler!.Messages[0]);

        await serverSession!.SendAndFlushAsync("pong");
        await WaitUntilAsync(() => clientHandler?.ReceivedCount == 1);
        Assert.Equal("pong", clientHandler!.Messages[0]);

        DisconnectReason? clientReason = null;
        DisconnectReason? serverReason = null;
        clientSession.Disconnected += (_, e) => clientReason = e.Reason;
        serverSession.Disconnected += (_, e) => serverReason = e.Reason;

        clientSession.Disconnect();

        await WaitUntilAsync(() => clientReason != null && serverReason != null);
        Assert.Equal(DisconnectReason.Local, clientReason);
        Assert.Equal(DisconnectReason.Remote, serverReason); // the peer-disconnect notification forwards the remote disconnect into the session
    }

    /// <summary>Four concurrent clients on one listener — all connect, round-trip, and the connection count is tracked exactly.</summary>
    [Fact]
    public async Task FourConcurrentClients_OnSingleListener_AllRoundTrip()
    {
        const int clientCount = 4;
        using var listener = new RudpListener(IPAddress.Loopback, 0);

        var serverSessions = new List<RudpSession>();
        var serverHandlers = new List<CollectHandler>();
        listener.Accepted += channel =>
        {
            CollectHandler? handler = null;
            RudpSession session = new(channel, new StringConverter(), s =>
            {
                handler = new CollectHandler(s);
                return handler;
            });

            lock (serverSessions)
            {
                serverSessions.Add(session);
                serverHandlers.Add(handler!);
            }
        };
        listener.Start(Plaintext());
        int port = listener.LocalPort;

        var clientSessions = new List<RudpSession>();
        try
        {
            for (int i = 0; i < clientCount; i++)
            {
                var connector = new RudpConnector();
                Assert.True(await connector.ConnectAsync("127.0.0.1", port), $"Client {i} failed to connect");

                RudpSession session = new(connector.Channel!, new StringConverter(), s => new CollectHandler(s));
                clientSessions.Add(session);
                await session.SendAndFlushAsync($"hello-{i}");
            }

            await WaitUntilAsync(() =>
            {
                lock (serverSessions) return serverSessions.Count == clientCount;
            });
            Assert.Equal(clientCount, listener.ActiveConnectionCount);

            // Every client's message must arrive in full at whichever server session receives it.
            await WaitUntilAsync(() =>
            {
                lock (serverHandlers) return serverHandlers.Sum(h => h.ReceivedCount) == clientCount;
            });

            var received = new List<string>();
            lock (serverHandlers)
            {
                foreach (CollectHandler handler in serverHandlers)
                {
                    received.AddRange(handler.Messages.Cast<string>());
                }
            }

            received.Sort(StringComparer.Ordinal);
            Assert.Equal(Enumerable.Range(0, clientCount).Select(i => $"hello-{i}").ToArray(), received);

            // channel disposal → connection count drops
            clientSessions[0].Dispose();
            await WaitUntilAsync(() => listener.ActiveConnectionCount == clientCount - 1);
        }
        finally
        {
            foreach (RudpSession session in clientSessions)
            {
                session.Dispose();
            }

            lock (serverSessions)
            {
                foreach (RudpSession session in serverSessions)
                {
                    session.Dispose();
                }
            }
        }
    }

    /// <summary>Sends with a different delivery method per message — all five methods round-trip one message each.</summary>
    [Fact]
    public async Task SendMessage_PerMessageDeliveryMethod_AllRoundTrip()
    {
        using var listener = new RudpListener(IPAddress.Loopback, 0);

        RudpSession? serverSession = null;
        CollectHandler? serverHandler = null;
        listener.Accepted += channel =>
            serverSession = new RudpSession(channel, new StringConverter(), session =>
            {
                serverHandler = new CollectHandler(session);
                return serverHandler;
            });
        listener.Start(Plaintext());
        int port = listener.LocalPort;

        var connector = new RudpConnector();
        Assert.True(await connector.ConnectAsync("127.0.0.1", port));
        using var clientSession = new RudpSession(connector.Channel!, new StringConverter(), s => new CollectHandler(s));
        await WaitUntilAsync(() => serverSession != null);

        RudpDeliveryMethod[] methods =
        {
            RudpDeliveryMethod.ReliableOrdered,
            RudpDeliveryMethod.ReliableUnordered,
            RudpDeliveryMethod.Sequenced,
            RudpDeliveryMethod.ReliableSequenced,
            RudpDeliveryMethod.Unreliable,
        };

        // Send one at a time and confirm arrival — removes Sequenced's ordering-loss race.
        for (int i = 0; i < methods.Length; i++)
        {
            await clientSession.SendAndFlushAsync($"msg-{methods[i]}", new RudpSendOptions(methods[i]));
            int expected = i + 1;
            await WaitUntilAsync(() => serverHandler?.ReceivedCount == expected);
        }

        Assert.Equal(methods.Select(m => $"msg-{m}").ToArray(), serverHandler!.Messages.Cast<string>().ToArray());
        Assert.True(clientSession.IsConnected());
        Assert.True(serverSession!.IsConnected());

        // The shared instances behave the same way (zero allocation on the send path).
        await clientSession.SendAndFlushAsync("via-static", RudpSendOptions.Unreliable);
        await WaitUntilAsync(() => serverHandler.ReceivedCount == methods.Length + 1);
    }

    /// <summary>
    /// Sending an over-MTU payload with a non-fragmentable method (Sequenced/ReliableSequenced/
    /// Unreliable) throws ArgumentException; the same size actually arrives with the fragmentable
    /// method (ReliableOrdered).
    /// </summary>
    [Fact]
    public async Task Send_OversizePayload_NonFragmentableMethod_ThrowsArgumentException()
    {
        using var listener = new RudpListener(IPAddress.Loopback, 0);

        var receivedLengths = new ConcurrentQueue<int>();
        IMessageChannel? serverChannel = null;
        listener.Accepted += channel =>
        {
            serverChannel = channel;
            channel.MessageReceived += payload => receivedLengths.Enqueue(payload.Length);
        };
        listener.Start(Plaintext());
        int port = listener.LocalPort;

        var connector = new RudpConnector();
        Assert.True(await connector.ConnectAsync("127.0.0.1", port));
        IMessageChannel clientChannel = connector.Channel!;
        await WaitUntilAsync(() => serverChannel != null);

        byte[] oversize = new byte[8192]; // comfortably exceeds the single-packet cap at loopback's initial MTU (1024)

        RudpSendOptions[] nonFragmentable =
        {
            RudpSendOptions.Sequenced,
            RudpSendOptions.ReliableSequenced,
            RudpSendOptions.Unreliable,
        };

        foreach (RudpSendOptions options in nonFragmentable)
        {
            ArgumentException error = await Assert.ThrowsAsync<ArgumentException>(
                () => clientChannel.SendAsync(oversize, options).AsTask());
            Assert.Contains("fragmentation", error.Message); // must be the channel's own pre-check, not a LiteNetLib internal exception.
        }

        Assert.Empty(receivedLengths); // rejected payloads never hit the wire

        await clientChannel.SendAsync(oversize, RudpSendOptions.ReliableOrdered);
        await WaitUntilAsync(() => !receivedLengths.IsEmpty);
        Assert.True(receivedLengths.TryDequeue(out int length));
        Assert.Equal(oversize.Length, length); // fragmentation → reassembly

        Assert.True(clientChannel.IsConnected); // channel-level check — not escalated to a session disconnect

        clientChannel.Dispose();
        serverChannel!.Dispose();
    }

    /// <summary>Connection requests over the MaxConnections cap are rejected immediately, never delivered to Accepted, and the slot is reclaimed.</summary>
    [Fact]
    public async Task MaxConnections_OverLimitRequest_IsRejected()
    {
        using var listener = new RudpListener(IPAddress.Loopback, 0);

        var accepted = new List<IMessageChannel>();
        listener.Accepted += channel =>
        {
            lock (accepted)
            {
                accepted.Add(channel);
            }
        };
        listener.Start(new RudpTransportOptions { MaxConnections = 2, AllowInsecurePlaintextDefaults = true });
        int port = listener.LocalPort;

        var sessions = new List<RudpSession>();
        try
        {
            for (int i = 0; i < 2; i++)
            {
                var connector = new RudpConnector();
                Assert.True(await connector.ConnectAsync("127.0.0.1", port));
                sessions.Add(new RudpSession(connector.Channel!, new StringConverter(), s => new CollectHandler(s)));
            }

            await WaitUntilAsync(() =>
            {
                lock (accepted) return accepted.Count == 2;
            });
            Assert.Equal(2, listener.ActiveConnectionCount);

            // Over the cap — the request is rejected and Accepted is not raised.
            // The rejection reaches the client immediately, without waiting for retries to
            // exhaust, so ConnectAsync ends false.
            var rejected = new RudpConnector();
            Assert.False(await rejected.ConnectAsync("127.0.0.1", port).WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Null(rejected.Channel);
            Assert.Equal(2, listener.ActiveConnectionCount);
            lock (accepted) Assert.Equal(2, accepted.Count);

            // after slot reclaim, a new accept succeeds
            lock (accepted) accepted[0].Dispose();
            await WaitUntilAsync(() => listener.ActiveConnectionCount == 1);

            var third = new RudpConnector();
            Assert.True(await third.ConnectAsync("127.0.0.1", port));
            sessions.Add(new RudpSession(third.Channel!, new StringConverter(), s => new CollectHandler(s)));
            await WaitUntilAsync(() =>
            {
                lock (accepted) return accepted.Count == 3;
            });
            Assert.Equal(2, listener.ActiveConnectionCount);
        }
        finally
        {
            foreach (RudpSession session in sessions)
            {
                session.Dispose();
            }

            lock (accepted)
            {
                foreach (IMessageChannel channel in accepted)
                {
                    channel.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// R4 — the per-address ceiling rejects a second peer from the same address while the first one
    /// holds a slot, and releases the booking on reclaim so the address's budget is free again.
    /// (Every loopback client is 127.0.0.1, only the port differs — the cap counts addresses, so
    /// two different clients necessarily collide here.)
    /// </summary>
    [Fact]
    public async Task Server_MaxConnectionsPerIp_RejectsSecondPeerFromSameAddress()
    {
        using var listener = new RudpListener(IPAddress.Loopback, 0);

        var accepted = new List<IMessageChannel>();
        listener.Accepted += channel =>
        {
            lock (accepted)
            {
                accepted.Add(channel);
            }
        };
        listener.Start(new RudpTransportOptions
        {
            MaxConnectionsPerIp = 1, // the global cap (1000) stays far away — only the address cap can reject
            DisconnectTimeout = 1000,
            AllowInsecurePlaintextDefaults = true,
        });
        int port = listener.LocalPort;

        var first = new RudpConnector();
        Assert.True(await first.ConnectAsync("127.0.0.1", port));
        using var firstSession = new RudpSession(first.Channel!, new StringConverter(), s => new CollectHandler(s));
        await WaitUntilAsync(() =>
        {
            lock (accepted) return accepted.Count == 1;
        });

        // Same address, second peer — rejected up front, so the client fails fast instead of retrying.
        var second = new RudpConnector();
        Assert.False(await second.ConnectAsync("127.0.0.1", port).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Null(second.Channel);
        Assert.Equal(1, listener.ActiveConnectionCount);
        lock (accepted) Assert.Single(accepted);

        // Slot reclaim releases the address booking too — the budget must be usable again.
        lock (accepted) accepted[0].Dispose();
        await WaitUntilAsync(() => listener.ActiveConnectionCount == 0);

        var third = new RudpConnector();
        Assert.True(await third.ConnectAsync("127.0.0.1", port));
        using var thirdSession = new RudpSession(third.Channel!, new StringConverter(), s => new CollectHandler(s));
        await WaitUntilAsync(() =>
        {
            lock (accepted) return accepted.Count == 2;
        });
        Assert.Equal(1, listener.ActiveConnectionCount);
    }

    /// <summary>
    /// Even when <c>InlineDispatch=true</c> is requested, the message channel (RUDP) forces
    /// queued dispatch — the polling thread is shared across sessions, so session B's
    /// round-trip must not stall because session A's dispatch is occupied by a slow handler.
    /// </summary>
    [Fact]
    public async Task InlineDispatchOnRUDP_ForcesQueuedDispatch_OtherSessionsUnstalled()
    {
        using var listener = new RudpListener(IPAddress.Loopback, 0);

        var serverSessions = new List<RudpSession>();
        BlockingHandler? stalling = null;
        CollectHandler? collecting = null;
        listener.Accepted += channel =>
        {
            lock (serverSessions)
            {
                var queueOptions = new MessageQueueOptions { InlineDispatch = true };
                if (serverSessions.Count == 0)
                {
                    serverSessions.Add(new RudpSession(channel, new StringConverter(),
                        s => stalling = new BlockingHandler(s), queueOptions));
                }
                else
                {
                    serverSessions.Add(new RudpSession(channel, new StringConverter(),
                        s => collecting = new CollectHandler(s), queueOptions));
                }
            }
        };
        listener.Start(Plaintext());
        int port = listener.LocalPort;

        var connectorA = new RudpConnector();
        Assert.True(await connectorA.ConnectAsync("127.0.0.1", port));
        using var clientA = new RudpSession(connectorA.Channel!, new StringConverter(), s => new CollectHandler(s));

        var connectorB = new RudpConnector();
        Assert.True(await connectorB.ConnectAsync("127.0.0.1", port));
        using var clientB = new RudpSession(connectorB.Channel!, new StringConverter(), s => new CollectHandler(s));

        await WaitUntilAsync(() =>
        {
            lock (serverSessions) return serverSessions.Count == 2;
        });
        Assert.NotNull(stalling);
        Assert.NotNull(collecting);

        // Occupy session A's handler for 3 seconds.
        await clientA.SendAndFlushAsync("block");
        await WaitUntilAsync(() => stalling!.Entered);

        // B's round-trip must be unaffected by the occupation (forced queueing).
        Stopwatch stopwatch = Stopwatch.StartNew();
        await clientB.SendAndFlushAsync("ping");
        await WaitUntilAsync(() => collecting!.ReceivedCount == 1);
        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromMilliseconds(1500),
            $"B's receive took {stopwatch.Elapsed} — the shared polling thread was occupied");

        // A's blocking message is eventually processed too.
        await WaitUntilAsync(() => stalling!.Completed == 1);
    }

    /// <summary>
    /// When the handler falls behind, the message channel (RUDP) cannot slow the peer down —
    /// <c>MaxPendingMessages</c> is enforced including messages held waiting for slots, and
    /// exceeding it fails closed with a flow-control disconnect (FlowControl). Combined with
    /// the preceding InlineDispatch forcing (queued dispatch), receive memory accumulation
    /// stays bounded.
    /// </summary>
    /// <remarks>
    /// The contract is asserted from a single <see cref="DisconnectedEventArgs"/> snapshot: the
    /// session latches whichever cause won (pipeline cap or transport cap) exactly once, so reason
    /// and exception must be read together — two separate fields would let this thread see the
    /// reason while the storing thread has not published the exception yet.
    /// </remarks>
    [Fact]
    public async Task ReceiveOverflow_OnMessageChannel_DisconnectsFailClosed()
    {
        using var listener = new RudpListener(IPAddress.Loopback, 0);

        DisconnectedEventArgs? serverDisconnect = null;
        var serverSessions = new List<RudpSession>();
        listener.Accepted += channel =>
        {
            RudpSession session = new(
                channel, new StringConverter(),
                s => new SlowHandler(s),
                new MessageQueueOptions { MaxPendingMessages = 8 });
            session.Disconnected += (_, e) => Volatile.Write(ref serverDisconnect, e);
            lock (serverSessions)
            {
                serverSessions.Add(session);
            }
        };
        listener.Start(Plaintext());
        int port = listener.LocalPort;

        var connector = new RudpConnector();
        Assert.True(await connector.ConnectAsync("127.0.0.1", port));
        IMessageChannel channel = connector.Channel!;
        await WaitUntilAsync(() =>
        {
            lock (serverSessions) return serverSessions.Count == 1;
        });

        // Flood over the raw channel — bypass the client pipeline's backpressure and
        // overwhelm server dispatch. The server handler holds 100ms per message, so
        // unprocessed messages pile up far past the cap (8).
        try
        {
            for (int i = 0; i < 200; i++)
            {
                await channel.SendAsync(Encoding.UTF8.GetBytes($"m{i}"), default, CancellationToken.None)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        catch
        {
            // Send failures after the disconnect are not under test.
        }

        // Flow-control disconnect — must end with FlowControl within the declared bound, not
        // unbounded accumulation.
        await WaitUntilAsync(() => Volatile.Read(ref serverDisconnect) is not null, timeoutMs: 10000);
        DisconnectedEventArgs disconnect = Volatile.Read(ref serverDisconnect)!;
        Assert.Equal(DisconnectReason.FlowControl, disconnect.Reason);
        Assert.NotNull(disconnect.Exception);
        Assert.Contains("flow control", disconnect.Exception!.Message);

        lock (serverSessions)
        {
            serverSessions[0].Dispose();
        }
    }

    /// <summary>
    /// <c>MaxFrameLength</c> applies to the message channel (RUDP) too — LiteNetLib has no
    /// useful reassembly cap of its own (MaxFragmentsCount ≈ 90MB), so over-limit payloads are
    /// rejected before deserialization and the session disconnects with Error (same contract
    /// as the byte-path framer, fail-closed).
    /// </summary>
    [Fact]
    public async Task OversizeMessage_OnMessageChannel_DisconnectsFailClosed()
    {
        using var listener = new RudpListener(IPAddress.Loopback, 0);

        DisconnectReason? serverReason = null;
        Exception? serverError = null;
        CollectHandler? serverHandler = null;
        var serverSessions = new List<RudpSession>();
        listener.Accepted += channel =>
        {
            RudpSession session = new(
                channel, new StringConverter(),
                s => serverHandler = new CollectHandler(s),
                new MessageQueueOptions { MaxFrameLength = 256 });
            session.Disconnected += (_, e) =>
            {
                serverReason = e.Reason;
                serverError = e.Exception;
            };
            lock (serverSessions)
            {
                serverSessions.Add(session);
            }
        };
        listener.Start(Plaintext());
        int port = listener.LocalPort;

        var connector = new RudpConnector();
        Assert.True(await connector.ConnectAsync("127.0.0.1", port));
        IMessageChannel channel = connector.Channel!;
        await WaitUntilAsync(() =>
        {
            lock (serverSessions) return serverSessions.Count == 1;
        });

        // Over-cap (256) payload — even delivered fragmented (ReliableOrdered), rejected on arrival.
        await channel.SendAsync(new byte[1024], default, CancellationToken.None)
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(5));

        await WaitUntilAsync(() => serverReason != null, timeoutMs: 10000);
        Assert.Equal(DisconnectReason.Error, serverReason);
        Assert.NotNull(serverError);
        Assert.Contains("limit", serverError!.Message);
        Assert.Equal(0, serverHandler?.ReceivedCount ?? 0); // rejected payloads never reach the handler

        lock (serverSessions)
        {
            serverSessions[0].Dispose();
        }
    }

    /// <summary>
    /// Message-channel (RUDP) sends also check <c>MaxFrameLength</c> before sending and isolate
    /// only the item — the receiver (same cap) would disconnect on an over-limit message, so
    /// the send fails locally (flush exception) before hitting the wire and the session stays
    /// connected (same contract as the byte path).
    /// </summary>
    [Fact]
    public async Task OversizeSend_OnMessageChannel_Isolated_SessionStaysConnected()
    {
        using var listener = new RudpListener(IPAddress.Loopback, 0);

        CollectHandler? serverHandler = null;
        var serverSessions = new List<RudpSession>();
        listener.Accepted += channel =>
        {
            RudpSession session = new(
                channel, new StringConverter(),
                s => serverHandler = new CollectHandler(s),
                new MessageQueueOptions { MaxFrameLength = 256 });
            lock (serverSessions)
            {
                serverSessions.Add(session);
            }
        };
        listener.Start(Plaintext());
        int port = listener.LocalPort;

        var connector = new RudpConnector();
        Assert.True(await connector.ConnectAsync("127.0.0.1", port));
        using var clientSession = new RudpSession(
            connector.Channel!, new StringConverter(), s => new CollectHandler(s),
            new MessageQueueOptions { MaxFrameLength = 256 });
        await WaitUntilAsync(() =>
        {
            lock (serverSessions) return serverSessions.Count == 1;
        });

        // Over-cap send — the flush must end locally with ArgumentException (integration-check
        // phrase — identical on both paths).
        string oversize = new string('x', 1024);
        ArgumentException error = await Assert.ThrowsAsync<ArgumentException>(
            () => clientSession.SendAndFlushAsync(oversize));
        Assert.Contains("greater than 0 and at most 256", error.Message);

        // The session stays alive, and the rejected message never hits the wire.
        Assert.True(clientSession.IsConnected());
        Assert.Equal(0, serverHandler?.ReceivedCount ?? 0);

        // A subsequent normal send round-trips.
        await clientSession.SendAndFlushAsync("ok");
        await WaitUntilAsync(() => serverHandler?.ReceivedCount == 1);
        Assert.Equal("ok", serverHandler!.Messages[0]);
        Assert.True(clientSession.IsConnected());

        lock (serverSessions)
        {
            serverSessions[0].Dispose();
        }
    }

    /// <summary>
    /// <c>ConnectTimeout</c> — makes the connect failure against an unresponsive (black-hole)
    /// host definitive within the configured time. The LiteNetLib default is fixed at ~5s of
    /// retransmission exhaustion (500ms × 10), so verify a connect to a local drop socket ends
    /// false within the bound (400ms).
    /// </summary>
    [Fact]
    public async Task ConnectTimeout_SilentHost_FailsFastWithinBound()
    {
        // Black hole — a local UDP socket that receives requests and silently discards them.
        // With no response, the connect attempt can only end by retransmission exhaustion.
        using var blackhole = new UdpClient();
        blackhole.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)blackhole.Client.LocalEndPoint!).Port;

        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    await blackhole.ReceiveAsync(); // discard on receipt — keep giving no response
                }
                catch
                {
                    return; // socket closed — test ending
                }
            }
        });

        Stopwatch stopwatch = Stopwatch.StartNew();
        bool ok = await new RudpConnector()
            .ConnectAsync("127.0.0.1", port, new RudpTransportOptions { ConnectTimeout = 400 })
            .WaitAsync(TimeSpan.FromSeconds(4));
        stopwatch.Stop();

        Assert.False(ok); // never connects to a black hole
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2.5),
            $"Connect failure took {stopwatch.Elapsed} to become definitive — ConnectTimeout not applied (default ≈5s)");
    }

    /// <summary>
    /// Verifies that after a failed retry, <c>Channel</c> is not left holding the previous
    /// connection's channel, and a retry against a live server returns a fresh channel (same
    /// contract as the TCP twin) — otherwise a reconnection loop keying off
    /// <c>Channel != null</c> would reuse a stale channel and cling to a dead connection.
    /// </summary>
    [Fact]
    public async Task Connect_FailedRetry_ClearsStaleChannel()
    {
        var connector = new RudpConnector();

        // 1) Success — obtain a channel, then dispose it (the normal reconnection-loop flow).
        using (var listener = new RudpListener(IPAddress.Loopback, 0))
        {
            var serverSessions = new List<RudpSession>();
            listener.Accepted += channel =>
            {
                RudpSession session = new(channel, new StringConverter(), s => new CollectHandler(s));
                lock (serverSessions) serverSessions.Add(session);
            };
            listener.Start(Plaintext());

            Assert.True(await connector.ConnectAsync("127.0.0.1", listener.LocalPort));
            Assert.NotNull(connector.Channel);
            IMessageChannel firstChannel = connector.Channel!;
            firstChannel.Dispose(); // the client channel tears down the internal host too

            // 2) Retry against the live server with the same connector — without clearing at
            // attempt start, PeerAccepted's "channel already present" guard would see the stale
            // channel and **discard the new channel**, so the retry never completes (a real
            // reconnection-loop defect). Per the contract, we get the new connection's new channel.
            Assert.True(await connector.ConnectAsync("127.0.0.1", listener.LocalPort)
                .WaitAsync(TimeSpan.FromSeconds(4)));
            Assert.NotNull(connector.Channel);
            Assert.NotSame(firstChannel, connector.Channel); // must be a new channel (not the stale one reused)

            // 3) Black hole (unresponsive UDP socket) + ConnectTimeout — same contract on the
            // retry-exhaustion (PeerFailed) path.
            using var blackhole = new UdpClient();
            blackhole.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            int blackholePort = ((IPEndPoint)blackhole.Client.LocalEndPoint!).Port;

            Assert.False(await connector
                .ConnectAsync("127.0.0.1", blackholePort, new RudpTransportOptions { ConnectTimeout = 400 })
                .WaitAsync(TimeSpan.FromSeconds(4)));
            Assert.Null(connector.Channel); // the previous connection's channel must not linger

            lock (serverSessions)
            {
                foreach (RudpSession session in serverSessions)
                {
                    session.Dispose();
                }
            }
        }
    }

    [Fact]
    public async Task Connect_NullHost_ThrowsArgumentNullException()
    {
        // Argument validation throws rather than returning a quiet false — same contract as
        // TcpConnector (unified 2026-09-13).
        var connector = new RudpConnector();
        await Assert.ThrowsAsync<ArgumentNullException>(() => connector.ConnectAsync(null!, 9));
        Assert.Null(connector.Channel);
    }

    /// <summary>
    /// Peer ids are reused after reclaim (LiteNetLib id pool). If the <b>late</b> Dispose of a
    /// disconnected session wrongly removed the registry entry of a new session that inherited
    /// the same id, the slot would be returned early and MaxConnections enforcement would
    /// break — verifies the owner-checked reclaim prevents this.
    /// </summary>
    [Fact]
    public async Task LateDispose_AfterPeerIdReuse_DoesNotCorruptNewSession()
    {
        using var listener = new RudpListener(IPAddress.Loopback, 0);

        var accepted = new List<IMessageChannel>();
        listener.Accepted += channel =>
        {
            lock (accepted)
            {
                accepted.Add(channel);
            }
        };
        listener.Start(new RudpTransportOptions { MaxConnections = 1, DisconnectTimeout = 300, AllowInsecurePlaintextDefaults = true });
        int port = listener.LocalPort;

        // 1) A connects — defer its channel disposal (late-disposal scenario).
        var connectorA = new RudpConnector();
        Assert.True(await connectorA.ConnectAsync("127.0.0.1", port, new RudpTransportOptions { DisconnectTimeout = 300 }));
        IMessageChannel channelA = connectorA.Channel!;
        await WaitUntilAsync(() =>
        {
            lock (accepted) return accepted.Count == 1;
        });

        // 2) A's peer times out silently → server reclaims; the peer id returns to the pool.
        await WaitUntilAsync(() => listener.ActiveConnectionCount == 0);
        lock (accepted) Assert.Single(accepted);

        // 3) B connects — with only one concurrent connection, it inherits A's peer id from
        // the pool (deterministic).
        var connectorB = new RudpConnector();
        Assert.True(await connectorB.ConnectAsync("127.0.0.1", port));
        IMessageChannel channelB = connectorB.Channel!;

        // Keepalive starts before any waiting: the listener's DisconnectTimeout (300ms) applies to
        // B too, and B's accept is reserved at OnConnectionRequest but notified at OnPeerConnected,
        // which are different polling moments. Under load that window exceeded 300ms, the silent B
        // peer was dropped before it was ever handed over, and the wait below timed out (observed
        // 1 in 8 runs).
        using var keepaliveCts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await channelB.SendAsync(Array.Empty<byte>(), default, keepaliveCts.Token);
                    await Task.Delay(100, keepaliveCts.Token);
                }
            }
            catch
            {
                // test ending or disconnect — ignore
            }
        });

        // Waiting on the slot count alone could run the assertion before the notification arrives —
        // wait for the hand-over itself.
        await WaitUntilAsync(() =>
        {
            lock (accepted) return accepted.Count == 2;
        });
        Assert.Equal(1, listener.ActiveConnectionCount);

        // 4) A's late Dispose — this is the server-side A channel (first item in the accepted
        //    list). It must not touch B's registry entry (B inherited the same id). (The
        //    client-side channel's Dispose is unrelated to the server registry.)
        IMessageChannel serverChannelA;
        lock (accepted)
        {
            serverChannelA = accepted[0];
        }
        serverChannelA.Dispose();
        await Task.Delay(300); // time for the (buggy) reclaim path to take effect, if it did

        // 5) Deterministic verdict: the cap (1) stays held by B, so C must be rejected.
        //    (In the buggy state, A's Dispose would return B's slot too and C would be accepted.)
        var connectorC = new RudpConnector();
        Assert.False(await connectorC.ConnectAsync("127.0.0.1", port).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, listener.ActiveConnectionCount);

        lock (accepted)
        {
            foreach (IMessageChannel ch in accepted)
            {
                ch.Dispose();
            }
        }
    }

    /// <summary>Stop then start resumes accepting on a fresh binding (listener reconfiguration lifecycle).</summary>
    [Fact]
    public async Task Restart_AfterStop_AcceptsOnNewPort()
    {
        using var listener = new RudpListener(IPAddress.Loopback, 0);

        var accepted = new List<IMessageChannel>();
        listener.Accepted += channel =>
        {
            lock (accepted)
            {
                accepted.Add(channel);
            }
        };

        try
        {
            listener.Start(Plaintext());
            int firstPort = listener.LocalPort;
            Assert.True(firstPort > 0);

            var connector1 = new RudpConnector();
            Assert.True(await connector1.ConnectAsync("127.0.0.1", firstPort));
            await WaitUntilAsync(() =>
            {
                lock (accepted) return accepted.Count == 1;
            });
            lock (accepted) accepted[0].Dispose();
            connector1.Channel!.Dispose();

            listener.Stop();
            listener.Start(Plaintext()); // restart — new host and binding

            int secondPort = listener.LocalPort;
            Assert.True(secondPort > 0);

            var connector2 = new RudpConnector();
            Assert.True(await connector2.ConnectAsync("127.0.0.1", secondPort));
            await WaitUntilAsync(() =>
            {
                lock (accepted) return accepted.Count == 2;
            });
            Assert.Equal(1, listener.ActiveConnectionCount);
        }
        finally
        {
            lock (accepted)
            {
                foreach (IMessageChannel ch in accepted)
                {
                    ch.Dispose();
                }
            }

            listener.Stop();
        }
    }

    /// <summary>Slow handler — holds 100ms per message to overwhelm receive dispatch.</summary>
    private sealed class SlowHandler : MessageHandler
    {
        public SlowHandler(ISession session)
            : base(session)
        {
            Register<string>(_ => Thread.Sleep(100));
        }
    }

    private sealed class BlockingHandler : MessageHandler
    {
        private int _entered;
        private int _completed;

        public BlockingHandler(ISession session)
            : base(session)
        {
            Register<string>(OnBlockingMessage);
        }

        public bool Entered => Volatile.Read(ref _entered) != 0;

        public int Completed => Volatile.Read(ref _completed);

        private void OnBlockingMessage(string message)
        {
            if (message != "block")
            {
                return;
            }

            Volatile.Write(ref _entered, 1);
            Thread.Sleep(3000); // occupies dispatch — on a shared polling thread this would block other sessions
            Volatile.Write(ref _completed, 1);
        }
    }

    /// <summary>
    /// An attacker that sends only a keyed connection request and then stays silent
    /// (incomplete handshake) must not hold a slot forever — the slot is reclaimed after
    /// DisconnectTimeout and normal clients keep being accepted.
    /// The connection-request packet is built directly in LiteNetLib 2.1.4 wire format
    /// (protocol id 13, ConnectRequest=6).
    /// </summary>
    [Fact]
    public async Task HostileStalledHandshake_HoldsTheOnlySlot_AndRefusesANormalClient()
    {
        using var listener = new RudpListener(IPAddress.Loopback, 0);

        // Collected, not disposed: disposing the attacker's channel inside the handler would hand
        // its slot straight back and the cap assertion below would test nothing.
        var accepted = new List<IMessageChannel>();
        listener.Accepted += channel =>
        {
            lock (accepted)
            {
                accepted.Add(channel);
            }
        };
        listener.Start(new RudpTransportOptions { MaxConnections = 1, DisconnectTimeout = 60000, AllowInsecurePlaintextDefaults = true });
        int port = listener.LocalPort;

        using var attacker = new UdpClient();
        attacker.Connect(IPAddress.Loopback, port);
        IPEndPoint attackerEndpoint = (IPEndPoint)attacker.Client.LocalEndPoint!;
        byte[] request = BuildConnectRequest(RudpTransportOptions.DefaultConnectionKey, attackerEndpoint);
        await attacker.SendAsync(request, request.Length);

        await WaitUntilAsync(() => listener.ActiveConnectionCount == 1);

        // The reservation lives for 60s, so it cannot expire while this assertion runs: a `true`
        // here means the cap is not enforced for a half-open handshake, not that the slot timed out.
        var blocked = new RudpConnector();
        Assert.False(await blocked.ConnectAsync("127.0.0.1", port,
            new RudpTransportOptions { AllowInsecurePlaintextDefaults = true, ConnectTimeout = 1000 }).WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(1, listener.ActiveConnectionCount);

        lock (accepted)
        {
            foreach (IMessageChannel channel in accepted)
            {
                channel.Dispose();
            }
        }
    }

    [Fact]
    public async Task HostileStalledHandshake_ReturnsSlotAfterTimeout()
    {
        using var listener = new RudpListener(IPAddress.Loopback, 0);

        var accepted = new List<IMessageChannel>();
        listener.Accepted += channel =>
        {
            lock (accepted)
            {
                accepted.Add(channel);
            }
        };
        listener.Start(new RudpTransportOptions { MaxConnections = 1, DisconnectTimeout = 1000, AllowInsecurePlaintextDefaults = true });
        int port = listener.LocalPort;

        // Send only a keyed connection request, then never respond — an exhaustion attack that
        // never completes the handshake.
        using var attacker = new UdpClient();
        attacker.Connect(IPAddress.Loopback, port); // sets the default remote — bind and SendAsync are decided here
        IPEndPoint attackerEndpoint = (IPEndPoint)attacker.Client.LocalEndPoint!;

        byte[] request = BuildConnectRequest(RudpTransportOptions.DefaultConnectionKey, attackerEndpoint);
        await attacker.SendAsync(request, request.Length);

        // The attacker's accept reservation takes the slot …
        await WaitUntilAsync(() => listener.ActiveConnectionCount == 1);

        // … and returns after DisconnectTimeout with the attacker still silent.
        await WaitUntilAsync(() => listener.ActiveConnectionCount == 0, timeoutMs: 10000);

        // Prove the slot is truly free — a normal client must be able to connect and round-trip.
        var connector = new RudpConnector();
        Assert.True(await connector.ConnectAsync("127.0.0.1", port));
        using var session = new RudpSession(connector.Channel!, new StringConverter(), s => new CollectHandler(s));
        Assert.True(session.IsConnected());

        // If the attacker's connection was delivered to Accepted, it lingers without a session —
        // dispose it so it doesn't stay on the accept path.
        lock (accepted)
        {
            foreach (IMessageChannel channel in accepted)
            {
                channel.Dispose();
            }

            accepted.Clear();
        }
    }

    /// <summary>
    /// Flooding connections with wrong keys (including rejected retries) leaves no slot
    /// residue — ActiveConnectionCount must always return to 0 and normal accepts must still
    /// work afterwards.
    /// </summary>
    [Fact]
    public async Task WrongKeyFlood_LeavesNoSlotResidue()
    {
        using var listener = new RudpListener(IPAddress.Loopback, 0);

        var accepted = new List<IMessageChannel>();
        listener.Accepted += channel =>
        {
            lock (accepted)
            {
                accepted.Add(channel);
            }
        };
        listener.Start(new RudpTransportOptions { MaxConnections = 1, ConnectionKey = "secret" });
        int port = listener.LocalPort;

        // Try connecting several times with wrong keys — all must be rejected and leave no
        // slot residue.
        for (int i = 0; i < 4; i++)
        {
            var bad = new RudpConnector();
            Assert.False(await bad.ConnectAsync("127.0.0.1", port, new RudpTransportOptions
            {
                ConnectionKey = $"wrong-key-{i}",
            }).WaitAsync(TimeSpan.FromSeconds(10)));
        }

        // If rejected attempts left residue on the slots, this fails here.
        await WaitUntilAsync(() => listener.ActiveConnectionCount == 0);

        // With the correct key, connecting still works.
        var good = new RudpConnector();
        Assert.True(await good.ConnectAsync("127.0.0.1", port, new RudpTransportOptions { ConnectionKey = "secret" }));
        using var session = new RudpSession(good.Channel!, new StringConverter(), s => new CollectHandler(s));
        Assert.True(session.IsConnected());

        await WaitUntilAsync(() =>
        {
            lock (accepted) return accepted.Count == 1;
        });
        Assert.Equal(1, listener.ActiveConnectionCount);
        lock (accepted) Assert.Single(accepted);
    }

    /// <summary>Both ends with the CRC32c layer enabled connect and round-trip both ways normally (the +4-byte wire path).</summary>
    [Fact]
    public async Task Crc32c_Enabled_RoundTrip()
    {
        using var listener = new RudpListener(IPAddress.Loopback, 0);
        var options = new RudpTransportOptions { Crc32cEnabled = true, AllowInsecurePlaintextDefaults = true };

        RudpSession? serverSession = null;
        CollectHandler? serverHandler = null;
        listener.Accepted += channel =>
            serverSession = new RudpSession(channel, new StringConverter(), session =>
            {
                serverHandler = new CollectHandler(session);
                return serverHandler;
            });
        listener.Start(options);
        int port = listener.LocalPort;

        var connector = new RudpConnector();
        Assert.True(await connector.ConnectAsync("127.0.0.1", port, options));

        CollectHandler? clientHandler = null;
        using var clientSession = new RudpSession(connector.Channel!, new StringConverter(), session =>
        {
            clientHandler = new CollectHandler(session);
            return clientHandler;
        });

        await WaitUntilAsync(() => serverSession != null);

        await clientSession.SendAndFlushAsync("ping");
        await WaitUntilAsync(() => serverHandler?.ReceivedCount == 1);
        Assert.Equal("ping", serverHandler!.Messages[0]);

        await serverSession!.SendAndFlushAsync("pong");
        await WaitUntilAsync(() => clientHandler?.ReceivedCount == 1);
        Assert.Equal("pong", clientHandler!.Messages[0]);
    }

    /// <summary>
    /// A CRC32c-enabled server discards checksum-violating connection-request packets **before
    /// protocol processing** — no slot is reserved, so a normal client can connect immediately
    /// with no exhaustion.
    /// </summary>
    [Fact]
    public async Task Crc32c_PacketWithoutChecksum_DroppedBeforeSlotReservation()
    {
        using var listener = new RudpListener(IPAddress.Loopback, 0);

        RudpSession? serverSession = null;
        listener.Accepted += channel =>
            serverSession = new RudpSession(channel, new StringConverter(), s => new CollectHandler(s));
        listener.Start(new RudpTransportOptions { MaxConnections = 1, Crc32cEnabled = true, AllowInsecurePlaintextDefaults = true });
        int port = listener.LocalPort;

        // Hand-built packet (no checksum) — sits in the same position as a corrupted/tampered packet.
        using var attacker = new UdpClient();
        attacker.Connect(IPAddress.Loopback, port);
        IPEndPoint attackerEndpoint = (IPEndPoint)attacker.Client.LocalEndPoint!;
        byte[] request = BuildConnectRequest(RudpTransportOptions.DefaultConnectionKey, attackerEndpoint);
        await attacker.SendAsync(request, request.Length);

        // Generously beyond the polling period (1ms) — if a slot had been reserved, CRC was ignored.
        await Task.Delay(400);
        Assert.Equal(0, listener.ActiveConnectionCount);

        // A normal (CRC-enabled) client can connect immediately — no exhaustion.
        var connector = new RudpConnector();
        Assert.True(await connector.ConnectAsync("127.0.0.1", port, new RudpTransportOptions { Crc32cEnabled = true }));
        await WaitUntilAsync(() => serverSession != null);
        Assert.Equal(1, listener.ActiveConnectionCount);

        serverSession?.Dispose();
    }

    /// <summary>
    /// Starting a server with the default connection key leaves a startup warning in Trace
    /// (public constant — nudges replacement). A custom key produces no warning, and the key
    /// value itself never appears anywhere on the path (secret handling).
    /// </summary>
    [Fact]
    public void DefaultConnectionKey_WarnsAtListenerStart_WithoutLeakingKey()
    {
        var capture = new TraceCapture();
        Trace.Listeners.Add(capture);
        try
        {
            using (var defaultListener = new RudpListener(IPAddress.Loopback, 0))
            {
                defaultListener.Start(new RudpTransportOptions { AllowInsecurePlaintextDefaults = true }); // default key (opt-in)
            }

            using (var customListener = new RudpListener(IPAddress.Loopback, 0))
            {
                customListener.Start(new RudpTransportOptions { ConnectionKey = "app-secret-1" });
            }

            Assert.Contains(capture.Messages, m => m.Contains("public default"));
            Assert.DoesNotContain(capture.Messages, m => m.Contains("app-secret-1")); // the key value must never be exposed
        }
        finally
        {
            Trace.Listeners.Remove(capture); // global listener — must be removed
        }
    }

    /// <summary>
    /// A disconnect landing in the accept(Accepted)→session-creation window never arrives as an
    /// event — the channel latch consumes it and the Session replay guarantee delivers it
    /// exactly once to late app subscribers (review P3 ① closure check).
    /// </summary>
    [Fact]
    public async Task TransportDisconnectBeforeSessionCreation_LatchedAndReplayed()
    {
        using var listener = new RudpListener(IPAddress.Loopback, 0);

        RudpMessageChannel? captured = null;
        listener.Accepted += channel => captured = channel as RudpMessageChannel; // no session created — reproduces the window
        listener.Start(Plaintext());
        int port = listener.LocalPort;

        var connector = new RudpConnector();
        Assert.True(await connector.ConnectAsync("127.0.0.1", port));
        await WaitUntilAsync(() => captured is not null);

        // Disconnect on a channel with no subscriber — simulates the pre-session-creation race
        // window (internal notification path).
        captured!.NotifyTransportDisconnected(DisconnectReason.Remote);

        RudpSession session = new(captured, new StringConverter(), s => new CollectHandler(s));
        Assert.False(session.IsConnected()); // latched disconnect consumed — immediately disconnected

        int fired = 0;
        DisconnectReason? observed = null;
        session.Disconnected += (_, e) =>
        {
            fired++;
            observed = e.Reason;
        };

        Assert.Equal(1, fired); // late-subscriber replay — cause preserved
        Assert.Equal(DisconnectReason.Remote, observed);
    }

    /// <summary>
    /// R15 — a peer that completes the connection request (reserving a slot) and then vanishes
    /// before it becomes a channel must return the reserved slot. Without that reclaim path a
    /// single such peer permanently consumes a slot, so the cap could only be recovered by a
    /// restart.
    /// </summary>
    [Fact]
    public async Task Server_ReclaimsSlot_WhenPeerVanishesBeforeChannel()
    {
        const string key = "reclaim-slot-key";
        using var listener = new RudpListener(IPAddress.Loopback, 0);

        var accepted = new List<IMessageChannel>();
        listener.Accepted += channel =>
        {
            lock (accepted)
            {
                accepted.Add(channel);
            }
        };
        listener.Start(new RudpTransportOptions { MaxConnections = 1, DisconnectTimeout = 500, ConnectionKey = key });
        int port = listener.LocalPort;

        // A keyed connection request from a raw socket — it reserves the only slot, then the socket
        // is closed so the peer disappears instead of completing the connection.
        using (var attacker = new UdpClient())
        {
            attacker.Connect(IPAddress.Loopback, port);
            IPEndPoint attackerEndpoint = (IPEndPoint)attacker.Client.LocalEndPoint!;
            byte[] request = BuildConnectRequest(key, attackerEndpoint);
            await attacker.SendAsync(request, request.Length);

            await WaitUntilAsync(() => listener.ActiveConnectionCount == 1); // the reserved slot
        }

        // The reservation must come back even though no channel was ever delivered to Accepted.
        await WaitUntilAsync(() => listener.ActiveConnectionCount == 0, timeoutMs: 10_000);

        // The cap is therefore free again — a normal client connects and stays connected.
        var connector = new RudpConnector();
        Assert.True(await connector.ConnectAsync("127.0.0.1", port, new RudpTransportOptions { ConnectionKey = key, DisconnectTimeout = 1000 }));
        using var session = new RudpSession(connector.Channel!, new StringConverter(), s => new CollectHandler(s));
        Assert.True(session.IsConnected());
        Assert.Equal(1, listener.ActiveConnectionCount);

        lock (accepted)
        {
            foreach (IMessageChannel channel in accepted)
            {
                channel.Dispose();
            }
        }
    }

    /// <summary>
    /// LiteNetLib 2.1.4 connection-request packet layout: [0]=ConnectRequest(6) with connectNum 0,
    /// [1..4]=protocol id 13, [5..12]=connectTime, [13..16]=peerId,
    /// [17]=address size, [18..]=IPv4 SocketAddress, followed by the key string
    /// (ushort length+1, UTF-8).
    /// </summary>
    private static byte[] BuildConnectRequest(string key, IPEndPoint attackerEndpoint)
    {
        byte[] keyBytes = Encoding.UTF8.GetBytes(key);
        SocketAddress address = new IPEndPoint(IPAddress.Loopback, attackerEndpoint.Port).Serialize();

        int dataOffset = 18 + address.Size;
        byte[] packet = new byte[dataOffset + 2 + keyBytes.Length];
        packet[0] = 0x06; // PacketProperty.ConnectRequest, connection number 0
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(1, 4), 13); // NetConstants.ProtocolId
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(5, 8), DateTime.UtcNow.Ticks);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(13, 4), 0x12345678); // own peer id
        packet[17] = (byte)address.Size;
        for (int i = 0; i < address.Size; i++)
        {
            packet[18 + i] = address[i];
        }

        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(dataOffset, 2), (ushort)(keyBytes.Length + 1));
        Buffer.BlockCopy(keyBytes, 0, packet, dataOffset + 2, keyBytes.Length);
        return packet;
    }
}
