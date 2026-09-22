using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Channels;
using LiteNetLib;
using LiteNetLib.Layers;
using LiteNetLib.Utils;
using SharedDisconnectReason = Communication.Shared.Connection.DisconnectReason;

namespace Communication.Network.RUDP;

/// <summary>
/// Owner of the LiteNetLib <c>NetManager</c> — one dedicated polling loop, a peer ↔ channel
/// registry, and the accept policy. Internal host shared by <c>RudpListener</c> and
/// <c>RudpConnector</c>; LiteNetLib types appear only inside this type and
/// <see cref="RudpMessageChannel"/>.
/// </summary>
/// <remarks>
/// <b>Throughput shape</b>: the socket receive is handled by LiteNetLib's internal thread;
/// this host drains events with a <b>single polling thread regardless of client count</b>.
/// Received payloads go from the channel into per-session dispatch queues in
/// <c>MessagePipeline</c>, so app handlers never run on the polling thread — one slow client
/// cannot block other connections.
/// </remarks>
internal sealed class RudpNetHost : INetEventListener, IDisposable
{
    // ponytail: fixed 1ms polling while any connection exists (minimizes game-traffic latency).
    //            Back off to 15ms only with zero connections to cut idle CPU on an empty server —
    //            ≤15ms extra delay for connect requests is negligible vs handshake RTT.
    //            Expose via RudpTransportOptions if low idle latency is ever needed.
    private const int ActivePollIntervalMs = 1;
    private const int IdlePollIntervalMs = 15;

    private readonly NetManager _manager;
    private readonly ConcurrentDictionary<int, RudpMessageChannel> _channels = new();
    private readonly string _connectionKey;
    private readonly int? _maxConnections;
    private readonly RudpTlsOptions? _tls;
    private Thread? _pollThread;
    private volatile bool _running;
    private bool _isServer;
    private int _connectionCount; // slots reserved on accept but not yet reclaimed — basis for MaxConnections enforcement
    private int _disposed;
    private long _lastPollErrorTick; // throttles repeated polling-error logs (once per second)
    private long _lastNetworkErrorTick; // throttles socket-error logs (ICMP unreachable storms etc.) to once per second

    internal RudpNetHost(RudpTransportOptions? options)
    {
        _connectionKey = options?.ConnectionKey ?? RudpTransportOptions.DefaultConnectionKey;
        _maxConnections = options?.MaxConnections;
        _tls = options?.Tls;
        _manager = new NetManager(this, options?.Crc32cEnabled == true ? new Crc32cLayer() : null)
        {
            DisconnectTimeout = options?.DisconnectTimeout ?? RudpTransportOptions.DefaultDisconnectTimeoutMs,
            IPv6Enabled = options?.IPv6 ?? false,
        };

        // Connect attempt cap: pulls failure against a silent host (black hole) within the
        // configured time. The LiteNetLib default is 500ms × 10 ≈ 5s fixed — converted to an
        // attempt cap at a 100ms retry interval.
        if (options?.ConnectTimeout is { } connectTimeoutMs)
        {
            _manager.ReconnectDelay = 100;
            _manager.MaxConnectAttempts = Math.Max(1, connectTimeoutMs / 100);
        }
    }

    /// <summary>The actual bound port. Used for tests/registration when accepting/connecting on port 0 (ephemeral port).</summary>
    internal int LocalPort => _manager.LocalPort;

    /// <summary>Channels accepted but not yet reclaimed. The basis for enforcing the <c>MaxConnections</c> cap.</summary>
    internal int ActiveConnectionCount => Volatile.Read(ref _connectionCount);

    /// <summary>Creates and announces a channel per established peer. With TLS set, arrives as the wrapped channel <b>after a successful handshake</b>.</summary>
    internal Action<IMessageChannel>? PeerAccepted { get; set; }

    /// <summary>Notified when a peer disconnects before becoming a channel — used to decide client connect failure.</summary>
    internal Action? PeerFailed { get; set; }

    /// <summary>Starts as a server. Connection requests are accepted after <c>MaxConnections</c> and connection-key checks.</summary>
    internal bool StartServer(IPAddress address, int port)
    {
        _isServer = true;
        bool isIPv6 = address.AddressFamily == AddressFamily.InterNetworkV6;
        if (!_manager.Start(isIPv6 ? IPAddress.Any : address, isIPv6 ? address : IPAddress.IPv6Any, port))
        {
            return false;
        }

        StartPollLoop();
        return true;
    }

    /// <summary>Starts as a client (binds an ephemeral local port). Incoming connection requests are rejected.</summary>
    internal bool StartClient()
    {
        _isServer = false;
        if (!_manager.Start())
        {
            return false;
        }

        StartPollLoop();
        return true;
    }

    /// <summary>Sends a connection request. The outcome arrives via <see cref="PeerAccepted"/>/<see cref="PeerFailed"/>.</summary>
    internal bool RequestConnect(string host, int port)
    {
        try
        {
            _manager.Connect(host, port, _connectionKey);
            return true;
        }
        catch (Exception e)
        {
            // Host resolution failure or socket error — treat as unable to connect.
            Trace.TraceError($"RUDP connect request failed ({host}:{port}): {e}");
            return false;
        }
    }

    internal void Stop()
    {
        // Notify live channels of the local shutdown directly — once the polling thread stops,
        // NetManager's disconnect events are never drained; without notifying here, sessions
        // would never learn of the disconnect (UDP has no EOF) and sends would quietly vanish
        // toward the dead peer. ReleaseChannel (from channel Dispose) has an owner check, so
        // there is no duplicate notification or reclaim.
        foreach (RudpMessageChannel channel in _channels.Values)
        {
            ReleaseChannel(channel, SharedDisconnectReason.Local);
        }

        // Stop NetManager first — Stop(true) sends a disconnect message to connected peers, so
        // they observe the disconnect as RemoteConnectionClose rather than a timeout. Tearing
        // down the polling thread afterwards is harmless.
        try
        {
            _manager.Stop(true);
        }
        catch (Exception e)
        {
            Trace.TraceError($"RUDP NetManager stop failed — ignoring: {e}");
        }

        _running = false;

        Thread? pollThread = _pollThread;
        _pollThread = null;
        if (pollThread != null && pollThread != Thread.CurrentThread)
        {
            pollThread.Interrupt();
            pollThread.Join(500); // the polling interval is at most 15ms, so normally this returns immediately
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Stop();
        _channels.Clear();
    }

    /// <summary>
    /// Reclaims the channel from the registry and notifies the session of the disconnect.
    /// The <c>TryRemove</c> is the exactly-once guard — even when local Dispose and remote
    /// disconnect race, the count and notification happen only once.
    /// </summary>
    internal void ReleaseChannel(RudpMessageChannel channel, SharedDisconnectReason reason)
    {
        // Peer ids are reused after reclaim (GetNextPeerId pool). Removing by id alone,
        // without an owner check, would let a late Dispose from a previous channel wrongly
        // remove the new session's registry entry — prematurely returning the slot count
        // (breaking cap enforcement) and orphaning the new channel at once. Reclaim only if
        // the current owner is this channel.
        if (!_channels.TryGetValue(channel.PeerId, out RudpMessageChannel? current) || !ReferenceEquals(current, channel))
        {
            return;
        }

        if (!_channels.TryRemove(channel.PeerId, out _))
        {
            return; // another thread reclaimed it in between — that side owns the count and notification
        }

        if (_isServer)
        {
            Interlocked.Decrement(ref _connectionCount);
        }

        channel.NotifyTransportDisconnected(reason);
    }

    private void StartPollLoop()
    {
        _running = true;
        _pollThread = new Thread(PollLoop)
        {
            IsBackground = true,
            Name = _isServer ? "RUDP listener poll" : "RUDP connector poll",
        };
        _pollThread.Start();
    }

    /// <summary>The dedicated polling thread — one loop per host, so thread count does not grow with connections.</summary>
    private void PollLoop()
    {
        while (_running)
        {
            try
            {
                _manager.PollEvents();
            }
            catch (Exception e)
            {
                // A polling exception that kills the thread would stall receiving for every
                // connection — isolate and continue. To keep repeated failures (1ms retries)
                // from flooding the log, the same error is logged at most once per second.
                long now = DateTime.UtcNow.Ticks;
                long last = Interlocked.Read(ref _lastPollErrorTick);
                if (now - last >= TimeSpan.TicksPerSecond && Interlocked.CompareExchange(ref _lastPollErrorTick, now, last) == last)
                {
                    Trace.TraceError($"RUDP polling exception — isolated, continuing: {e}");
                }
            }

            try
            {
                // With at least one connection, always poll at 1ms (no traffic latency) —
                // the backoff applies only with zero connections (empty host).
                Thread.Sleep(_channels.IsEmpty ? IdlePollIntervalMs : ActivePollIntervalMs);
            }
            catch (ThreadInterruptedException)
            {
                return; // woken by Stop() — exit
            }
        }
    }

    // ---- INetEventListener (called on the polling thread) ----

    public void OnConnectionRequest(ConnectionRequest request)
    {
        if (!_isServer)
        {
            request.Reject(); // clients don't take incoming connections — protects the ephemeral port
            return;
        }

        // Reserve a slot before accepting — prevents several requests in the same polling batch from racing past the cap together.
        int active = Interlocked.Increment(ref _connectionCount);
        if (_maxConnections is { } max && active > max)
        {
            Interlocked.Decrement(ref _connectionCount);
            request.Reject();
            return;
        }

        if (request.AcceptIfKey(_connectionKey) is null)
        {
            Interlocked.Decrement(ref _connectionCount); // key mismatch — not accepted, so the slot is returned
        }
    }

    public void OnPeerConnected(NetPeer peer)
    {
        // The client host has exactly one peer, so the channel owns the host (polling thread +
        // NetManager) too — disposing just the session/channel leaves nothing behind. A server
        // shares one host across many peers, so it does not take ownership.
        RudpMessageChannel channel = new(this, peer, ownsHost: !_isServer);
        _channels[peer.Id] = channel;

        if (_tls is not null)
        {
            StartTlsHandshake(channel); // running the handshake on the polling thread would stall the whole event drain — dedicated task
            return;
        }

        DeliverAccepted(channel);
    }

    /// <summary>Delivers the channel to the subscriber — reads the latest subscriber per accept (subscribers added after Start still receive; same contract as TcpListener).</summary>
    private void DeliverAccepted(IMessageChannel channel)
    {
        Action<IMessageChannel>? accepted = PeerAccepted;
        if (accepted is null)
        {
            channel.Dispose(); // no subscriber — dispose so the connection doesn't leak
            return;
        }

        try
        {
            accepted.Invoke(channel);
        }
        catch (Exception e)
        {
            Trace.TraceError($"RUDP accept handler exception — disposed the channel, continuing: {e}");
            channel.Dispose();
        }
    }

    /// <summary>
    /// Handshake gate for TLS-enabled connections — on success, hands the wrapped channel to
    /// <see cref="PeerAccepted"/>; on failure/timeout the channel is discarded (server:
    /// ReleaseChannel → slot reclaim; client: teardown down to the host + definitive connect failure).
    /// </summary>
    private void StartTlsHandshake(RudpMessageChannel channel)
    {
        RudpDtlsTransport transport = new(channel);
        RudpTlsOptions tls = _tls!;

        _ = Task.Run(async () =>
        {
            Org.BouncyCastle.Tls.DtlsTransport dtls;
            try
            {
                dtls = await RudpDtlsHandshake.RunAsync(transport, tls, _isServer).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Trace.TraceError($"RUDP TLS handshake failed — tearing down the connection: {e}");
                transport.Close();
                transport.Dispose(); // disposes the wait semaphore too (the pump hasn't started — no other waiters)
                if (!_isServer)
                {
                    PeerFailed?.Invoke(); // client: definitive connect failure (completes the connector)
                }

                channel.Dispose();
                return;
            }

            // Success — even if the channel was already reclaimed (e.g. by Stop), the latch
            // reclaim at the session-creation window reports the disconnect.
            DeliverAccepted(new RudpTlsChannel(channel, transport, dtls));
        });
    }

    public void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
    {
        if (_channels.TryGetValue(peer.Id, out RudpMessageChannel? channel))
        {
            ReleaseChannel(channel, MapDisconnectReason(disconnectInfo.Reason));
            return;
        }

        PeerFailed?.Invoke(); // disconnected before becoming a channel — client connect failure
    }

    public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
    {
        try
        {
            if (_channels.TryGetValue(peer.Id, out RudpMessageChannel? channel))
            {
                // The payload is valid only inside the callback (IMessageChannel contract) —
                // the pipeline deserializes (copies) right here.
                channel.DeliverReceived(reader.GetRemainingBytesMemory());
            }
        }
        catch (Exception e)
        {
            Trace.TraceError($"RUDP receive processing exception — isolated, continuing: {e}");
        }
        finally
        {
            reader.Recycle(); // AutoRecycle=false — the caller must return it to the pool
        }
    }

    public void OnNetworkError(IPEndPoint endPoint, SocketError socketError)
    {
        // Log at most once per second so an ICMP-unreachable storm after mass client death
        // doesn't flood the log (same convention as the polling-exception throttle — what was
        // dropped is left only as a record).
        long now = DateTime.UtcNow.Ticks;
        long last = Interlocked.Read(ref _lastNetworkErrorTick);
        if (now - last >= TimeSpan.TicksPerSecond && Interlocked.CompareExchange(ref _lastNetworkErrorTick, now, last) == last)
        {
            Trace.TraceError($"RUDP socket error ({endPoint}): {socketError}");
        }
    }

    public void OnNetworkLatencyUpdate(NetPeer peer, int latency)
    {
    }

    public void OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType)
        => reader.Recycle(); // not accepting unconnected messages — just recycle to the pool

    public void OnMessageDelivered(NetPeer peer, object userData)
    {
    }

    public void OnNtpResponse(NtpPacket packet)
    {
    }

    public void OnPeerAddressChanged(NetPeer peer, IPEndPoint previousAddress)
    {
    }

    private static SharedDisconnectReason MapDisconnectReason(DisconnectReason reason) => reason switch
    {
        DisconnectReason.Timeout => SharedDisconnectReason.Timeout,
        DisconnectReason.RemoteConnectionClose => SharedDisconnectReason.Remote,
        DisconnectReason.DisconnectPeerCalled => SharedDisconnectReason.Local,
        _ => SharedDisconnectReason.Error, // ConnectionFailed, HostUnreachable, InvalidProtocol, UnknownHost, etc.
    };
}
