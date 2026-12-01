using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Channels;
using Communication.Shared.Observability;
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
    // Poll cadence. Under event traffic the loop stays at 1ms; a sustained quiet streak with live
    // channels walks the ladder below, so an idle-but-connected host stops waking ~1000 times per
    // second. Any listener event (receive, connect, disconnect, latency update) resets it to the
    // shortest interval immediately, so the backoff never shows up under event traffic. The send
    // path does not touch this counter — LiteNetLib triggers its own update/send thread, so a
    // push-only host that stays quiet is meant to sit on the cap until a reply arrives.
    private const int ActivePollIntervalMs = 1;
    private const int IdlePollIntervalMs = 15;

    /// <summary>Quiet cycles at 1ms before the loop takes one ladder step (~100ms of silence).</summary>
    // ponytail ceiling: a quiet streak is the only thing that costs latency — one full streak at
    // 1ms before any step, so a sparse-but-live session pays nothing. The ladder caps at 5ms
    // (200 wakeups/s, 5x fewer than a fixed 1ms loop); the no-channel interval stays 15ms and is
    // never used while a connection exists (REG-5). Raise QuietCyclesPerStep, not the cap, if
    // wakeups still matter more than the first-packet delay after true idle.
    private const int QuietCyclesPerStep = 100;

    /// <summary>Backoff ladder for sustained event-free poll cycles — the last entry is the cap.</summary>
    private static readonly int[] PollBackoffIntervalsMs = { ActivePollIntervalMs, 5 };

    private readonly NetManager _manager;
    private readonly ConcurrentDictionary<int, RudpMessageChannel> _channels = new();

    // Per-IP ceiling (R4): each accepted peer holds one booking against its remote address for as
    // long as it occupies a slot, and every release path removes the pairing exactly once.
    private readonly ConcurrentDictionary<IPAddress, PerIpCounter> _perIpCounts = new();
    private readonly ConcurrentDictionary<int, IPAddress> _perIpPeerAddress = new();

    // Address booked for the connection request currently being processed. Written and read only
    // from INetEventListener callbacks, which all run on the polling thread (see the class doc) —
    // no lock, no interleaving, and OnPeerConnected may claim it from inside AcceptIfKey.
    private IPAddress? _pendingRequestAddress;

    // Accepted peers that have no channel yet — each one holds a slot reserved by
    // OnConnectionRequest, so a disconnect before channel creation returns it exactly once (R15).
    private readonly ConcurrentDictionary<int, byte> _reservedSlots = new();
    private readonly SemaphoreSlim _handshakeGate; // bounds simultaneous DTLS handshakes (R17)
    private readonly AttemptRateGate? _attemptRateGate; // bounds connection attempts per source address (R4 rate axis)
    private readonly string _connectionKey;
    private readonly int? _maxConnections;
    private readonly int? _maxConnectionsPerIp;
    private readonly RudpTlsOptions? _tls;
    private Thread? _pollThread;
    private volatile bool _running;
    private bool _isServer;
    private int _connectionCount; // slots reserved on accept but not yet reclaimed — basis for MaxConnections enforcement
    private int _disposed;
    private long _lastHandshakeRejectLogMs; // throttles the handshake-rejection warning to one line per second
    private int _pollEvents; // set by any event callback on the polling thread — resets the poll backoff (R9)
    private int _quietPollCycles; // consecutive event-free cycles with live channels — drives the backoff ladder
    private long _lastPollErrorTick; // throttles repeated polling-error logs (once per second)
    private long _lastNetworkErrorTick; // throttles socket-error logs (ICMP unreachable storms etc.) to once per second

    internal RudpNetHost(RudpTransportOptions? options)
    {
        _connectionKey = options?.ConnectionKey ?? RudpTransportOptions.DefaultConnectionKey;
        _maxConnections = options?.MaxConnections ?? RudpTransportOptions.DefaultMaxConnections;
        _maxConnectionsPerIp = options?.MaxConnectionsPerIp;
        MaxPendingReliablePackets = options?.MaxPendingReliablePackets ?? RudpTransportOptions.DefaultMaxPendingReliablePackets;
        _tls = options?.Tls;
        _manager = new NetManager(this, options?.Crc32cEnabled == true ? new Crc32cLayer() : null)
        {
            DisconnectTimeout = options?.DisconnectTimeout ?? RudpTransportOptions.DefaultDisconnectTimeoutMs,
            IPv6Enabled = options?.IPv6 ?? false,
        };

        // Reassembly ceiling (R7): LiteNetLib's default fragment cap (~65k fragments ≈ 90MB) is
        // far above the pipeline's MaxFrameLength, so memory is already committed during
        // reassembly — long before the pipeline-level frame check can reject the message.
        // Reassembly ceiling: an explicit value wins; otherwise derive a bound from the frame limit
        // so the default deployment cannot buffer ~90MB per peer before the pipeline rejects a frame.
        int fragments = options?.MaxFragmentsCount ?? DefaultMaxFragmentsFor(DefaultReassembledFrameBudget);
        _manager.MaxFragmentsCount = (ushort)Math.Min(fragments, ushort.MaxValue);

        // Connect attempt cap: pulls failure against a silent host (black hole) within the
        // configured time. The LiteNetLib default is 500ms × 10 ≈ 5s fixed — converted to an
        // attempt cap at a 100ms retry interval.
        if (options?.ConnectTimeout is { } connectTimeoutMs)
        {
            _manager.ReconnectDelay = 100;
            _manager.MaxConnectAttempts = Math.Max(1, connectTimeoutMs / 100);
        }

        // A DTLS handshake blocks synchronously for up to HandshakeTimeout, so its concurrency is
        // capped — a connect flood waits for a permit instead of spawning unbounded blocking work.
        int maxHandshakes = options?.MaxConcurrentHandshakes ?? RudpTransportOptions.DefaultMaxConcurrentHandshakes;
        _handshakeGate = new SemaphoreSlim(maxHandshakes, maxHandshakes);

        // Attempt-rate axis: refused before any slot is booked, so connect/drop churn cannot cycle
        // the per-address and global budgets.
        _attemptRateGate = options?.ConnectionAttemptsPerSecond is { } attemptsPerSecond
            ? new AttemptRateGate(attemptsPerSecond)
            : null;
    }

    /// <summary>The actual bound port. Used for tests/registration when accepting/connecting on port 0 (ephemeral port).</summary>
    internal int LocalPort => _manager.LocalPort;

    /// <summary>Channels accepted but not yet reclaimed. The basis for enforcing the <c>MaxConnections</c> cap.</summary>
    internal int ActiveConnectionCount => Volatile.Read(ref _connectionCount);

    /// <summary>
    /// Cap on packets already waiting in a peer's reliable send queue — enforced per send by
    /// <see cref="RudpMessageChannel"/> (R5). <c>null</c> disables the check.
    /// </summary>
    internal int? MaxPendingReliablePackets { get; }

    /// <summary>Frame budget the default fragment ceiling is derived from — matches the pipeline's default MaxFrameLength (4MB).</summary>
    private const int DefaultReassembledFrameBudget = 4 * 1024 * 1024;

    /// <summary>Conservative datagram payload used to derive a fragment bound from a frame limit (~1200B MTU minus headers).</summary>
    private const int FragmentPayloadBytes = 1200;

    /// <summary>Fragment ceiling derived from the frame limit: a peer cannot buffer much more than one maximal frame before reassembly.</summary>
    private static int DefaultMaxFragmentsFor(int maxFrameLength)
        => Math.Max(64, maxFrameLength / FragmentPayloadBytes + 8);

    /// <summary>Whether the per-address ceiling is configured — booking and release are skipped entirely when it is not.</summary>
    private bool PerIpCapped => _maxConnectionsPerIp is not null;

    /// <summary>Creates and announces a channel per established peer. With TLS set, arrives as the wrapped channel <b>after a successful handshake</b>.</summary>
    internal Action<IMessageChannel>? PeerAccepted { get; set; }

    /// <summary>Notified when a peer disconnects before becoming a channel — used to decide client connect failure.</summary>
    internal Action? PeerFailed { get; set; }

    /// <summary>Starts as a server. Connection requests are accepted after <c>MaxConnections</c> and connection-key checks.</summary>
    internal bool StartServer(IPAddress address, int port)
    {
        _isServer = true;
        // Bind only the requested address family. Passing the opposite wildcard as the second
        // argument makes LiteNetLib listen on every interface of that family too, which silently
        // widens a loopback/private bind to the whole network (security review round 2).
        bool isIPv6 = address.AddressFamily == AddressFamily.InterNetworkV6;
        IPAddress? secondary = null;
        if (isIPv6)
        {
            secondary = address.Equals(IPAddress.IPv6Any) ? IPAddress.Any : null;
        }
        else
        {
            secondary = address.Equals(IPAddress.Any) ? IPAddress.IPv6Any : null;
        }

        if (!_manager.Start(address, secondary, port))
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
        _perIpPeerAddress.Clear(); // the host is dead — nothing left to account for
        _perIpCounts.Clear();
    }

    /// <summary>
    /// Reclaims the channel from the registry and notifies the session of the disconnect.
    /// The <c>TryRemove</c> is the exactly-once guard — even when local Dispose and remote
    /// disconnect race, the count and notification happen only once. <paramref name="exception"/>
    /// is the transport-side cause when the transport has one, and stays <c>null</c> for a
    /// normal close.
    /// </summary>
    internal void ReleaseChannel(RudpMessageChannel channel, SharedDisconnectReason reason, Exception? exception = null)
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
            ReturnReservedSlot();
            ReleasePeerAddress(channel.PeerId);
        }

        _reservedSlots.TryRemove(channel.PeerId, out _); // a reservation can never outlive the channel (R15)
        channel.NotifyTransportDisconnected(reason, exception);
    }

    /// <summary>
    /// Returns one accepted-connection slot. Deliberately a clamped decrement: whichever return
    /// path fires (cap rejection, key mismatch, channel reclaim, pre-channel disconnect), the
    /// counter can never go negative (R15).
    /// </summary>
    private void ReturnReservedSlot()
    {
        while (true)
        {
            int current = Volatile.Read(ref _connectionCount);
            if (current <= 0)
            {
                return; // nothing reserved — a late/duplicate event must not underflow the counter
            }

            if (Interlocked.CompareExchange(ref _connectionCount, current - 1, current) == current)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Folds IPv4-mapped IPv6 addresses onto IPv4 so one host cannot double its per-address
    /// budget by switching address family (R4).
    /// </summary>
    private static IPAddress NormalizeAddress(IPAddress address)
        => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    /// <summary>
    /// Books one live connection against the address and returns the running count (0 when the
    /// per-address cap is unset — nothing is tracked then).
    /// </summary>
    private int BookAddress(IPAddress address)
    {
        if (!PerIpCapped)
        {
            return 0;
        }

        return Interlocked.Increment(ref _perIpCounts.GetOrAdd(address, static _ => new PerIpCounter()).Count);
    }

    /// <summary>
    /// Releases one booking. A clamped decrement, like <see cref="ReturnReservedSlot"/>: a duplicate
    /// release can never underflow the count. The entry is dropped at zero so the map stays bounded
    /// by the live address count; a booking racing that drop can lose at most its own increment for
    /// the duration of the window, which only makes the per-address cap momentarily looser — the
    /// global <c>MaxConnections</c> ceiling is unaffected (R4).
    /// </summary>
    private void ReleaseAddress(IPAddress address)
    {
        if (!PerIpCapped)
        {
            return;
        }

        while (true)
        {
            if (!_perIpCounts.TryGetValue(address, out PerIpCounter? counter))
            {
                return;
            }

            int current = Volatile.Read(ref counter.Count);
            if (current <= 0)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref counter.Count, current - 1, current) != current)
            {
                continue;
            }

            if (current == 1)
            {
                // Removing the exact key/value pair keeps a concurrent booking that grabbed a
                // fresh counter for the same address intact (R4).
                ((ICollection<KeyValuePair<IPAddress, PerIpCounter>>)_perIpCounts)
                    .Remove(new KeyValuePair<IPAddress, PerIpCounter>(address, counter));
            }

            return;
        }
    }

    /// <summary>
    /// Releases the per-address booking paired with a peer. The <c>TryRemove</c> is the
    /// exactly-once guard shared by the channel-reclaim and pre-channel-disconnect paths (R4) —
    /// the same shape as <see cref="ReturnReservedSlot"/>.
    /// </summary>
    private void ReleasePeerAddress(int peerId)
    {
        if (!PerIpCapped)
        {
            return;
        }

        if (_perIpPeerAddress.TryRemove(peerId, out IPAddress? address))
        {
            ReleaseAddress(address);
        }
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
            Volatile.Write(ref _pollEvents, 0);

            try
            {
                _manager.PollEvents();
            }
            catch (Exception e)
            {
                // A polling exception that kills the thread would stall receiving for every
                // connection — isolate and continue. To keep repeated failures from flooding
                // the log, the same error is logged at most once per second.
                long now = DateTime.UtcNow.Ticks;
                long last = Interlocked.Read(ref _lastPollErrorTick);
                if (now - last >= TimeSpan.TicksPerSecond && Interlocked.CompareExchange(ref _lastPollErrorTick, now, last) == last)
                {
                    Trace.TraceError($"RUDP polling exception — isolated, continuing: {e}");
                }
            }

            int sleepMs = NextPollIntervalMs(!_channels.IsEmpty, Volatile.Read(ref _pollEvents) != 0, ref _quietPollCycles);

            try
            {
                Thread.Sleep(sleepMs);
            }
            catch (ThreadInterruptedException)
            {
                return; // woken by Stop() — exit
            }
        }
    }

    /// <summary>
    /// Sleep length for the next poll cycle. Any event — or a host with no channels — resets the
    /// ladder, so only a sustained quiet streak with live channels back off; traffic always polls at
    /// <see cref="ActivePollIntervalMs"/>. Pure and side-effect-free apart from the streak counter,
    /// so the cadence contract is testable without wall-clock timing.
    /// </summary>
    internal static int NextPollIntervalMs(bool hasChannels, bool hadEvents, ref int quietCycles)
    {
        if (!hasChannels)
        {
            quietCycles = 0;
            return IdlePollIntervalMs; // nothing to lose but connect-request latency
        }

        if (hadEvents)
        {
            quietCycles = 0;
            return ActivePollIntervalMs; // traffic — stay on the low-latency interval
        }

        quietCycles++;
        int step = Math.Min(PollBackoffIntervalsMs.Length - 1, quietCycles / QuietCyclesPerStep);
        return PollBackoffIntervalsMs[step];
    }

    // ---- INetEventListener (called on the polling thread) ----

    public void OnConnectionRequest(ConnectionRequest request)
    {
        if (!_isServer)
        {
            CommunicationMetrics.RecordConnectRejected("not_server", CommunicationMetrics.TransportRudp);
            request.Reject(); // clients don't take incoming connections — protects the ephemeral port
            return;
        }

        Volatile.Write(ref _pollEvents, 1);

        // Book the request against its remote address before accepting, so several requests in the
        // same polling batch cannot race past the per-address ceiling together (R4).
        IPAddress remoteAddress = NormalizeAddress(request.RemoteEndPoint.Address);

        // Rate axis first: an attempt over the per-address rate is refused before a slot or a
        // booking exists, so connect/drop churn cannot cycle the budgets (R4).
        if (_attemptRateGate is { } attemptRate && !attemptRate.TryAcquire(remoteAddress))
        {
            CommunicationMetrics.RecordConnectRejected("rate_limited_per_ip", CommunicationMetrics.TransportRudp);
            request.Reject();
            return;
        }

        int perIpActive = BookAddress(remoteAddress);

        // Reserve a slot before accepting — prevents several requests in the same polling batch from racing past the cap together.
        int active = Interlocked.Increment(ref _connectionCount);
        bool overConnections = _maxConnections is { } max && active > max;
        bool overPerIp = _maxConnectionsPerIp is { } perIpMax && perIpActive > perIpMax;
        if (overConnections || overPerIp)
        {
            CommunicationMetrics.RecordConnectRejected(
                overConnections ? "max_connections" : "max_connections_per_ip",
                CommunicationMetrics.TransportRudp);
            ReleaseAddress(remoteAddress);
            ReturnReservedSlot();
            request.Reject();
            return;
        }

        // From here the booking is paired with the peer that the accept produces: OnPeerConnected
        // claims it (it normally runs inside AcceptIfKey), and when the notification is deferred the
        // claim happens right after the accept — either way a peer that never becomes a channel
        // still releases its booking on disconnect (R4).
        if (PerIpCapped)
        {
            _pendingRequestAddress = remoteAddress;
        }

        NetPeer? peer = request.AcceptIfKey(_connectionKey);
        if (peer is null)
        {
            _pendingRequestAddress = null;
            CommunicationMetrics.RecordConnectRejected("key_mismatch", CommunicationMetrics.TransportRudp);
            ReleaseAddress(remoteAddress); // key mismatch — not accepted, so the booking is returned
            ReturnReservedSlot(); // key mismatch — not accepted, so the slot is returned
            return;
        }

        if (_pendingRequestAddress is { } booked)
        {
            // OnPeerConnected did not run inside AcceptIfKey (deferred event drain) — pair the
            // booking here so the pre-channel disconnect path can find it (R4).
            _pendingRequestAddress = null;
            _perIpPeerAddress[peer.Id] = booked;
        }

        // Accepted — the peer now owns the reserved slot until it becomes a channel. LiteNetLib
        // normally raises OnPeerConnected from inside AcceptIfKey (the channel already owns the
        // slot then); when it does not, the reservation is tracked here so that a peer which
        // vanishes before becoming a channel still returns its slot (R15).
        if (!_channels.ContainsKey(peer.Id))
        {
            _reservedSlots[peer.Id] = 0;
        }
    }

    public void OnPeerConnected(NetPeer peer)
    {
        Volatile.Write(ref _pollEvents, 1);

        // Pair the per-address booking from OnConnectionRequest with this peer before the channel
        // exists, so every release path can find it (R4). Client hosts never book — the field is
        // only set on the server accept path.
        if (_isServer && _pendingRequestAddress is { } bookedAddress)
        {
            _pendingRequestAddress = null;
            _perIpPeerAddress[peer.Id] = bookedAddress;
        }

        // The channel takes over the slot reserved by OnConnectionRequest — from here only the
        // channel path (ReleaseChannel) returns it (R15).
        _reservedSlots.TryRemove(peer.Id, out _);

        // The client host has exactly one peer, so the channel owns the host (polling thread +
        // NetManager) too — disposing just the session/channel leaves nothing behind. A server
        // shares one host across many peers, so it does not take ownership.
        RudpMessageChannel channel = new(this, peer, ownsHost: !_isServer);
        _channels[peer.Id] = channel;

        // A Tls object alone is not "TLS on": the server path needs an actual certificate, or the
        // channel would be delivered in plaintext while the operator believes it is encrypted
        // (COM-ARCH-019). RudpListener.Start rejects that configuration before binding; this check
        // keeps the accept path itself from treating a certificate-less server as TLS-enabled.
        if (_tls is not null && (!_isServer || _tls.ServerCertificate is not null))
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
        // Gate first, on the polling thread, without blocking: a rejected handshake must not cost a
        // dedicated thread, a transport object or an unthrottled log line (round-3 review NEW#2),
        // and the peer must actually be torn down — returning the slot alone left a ghost peer
        // alive past MaxConnections (round-3 review NEW#1).
        bool admitted;
        try
        {
            admitted = _handshakeGate.Wait(0);
        }
        catch (ObjectDisposedException)
        {
            admitted = false;
        }

        if (!admitted)
        {
            CommunicationMetrics.RecordHandshakeFailed("handshake_limit", CommunicationMetrics.TransportRudp);
            if (_isServer)
            {
                CommunicationMetrics.RecordConnectRejected("handshake_limit", CommunicationMetrics.TransportRudp);
            }

            TraceRejectionThrottled();
            channel.Dispose(); // disconnects the peer and reclaims the slot
            if (!_isServer)
            {
                PeerFailed?.Invoke(); // client: definitive connect failure (completes the connector)
            }

            return;
        }

        RudpDtlsTransport transport = new(channel, _tls!);
        transport.DispatchThreadId = Environment.CurrentManagedThreadId; // test seam (COM-PERF-003)

        // Direct call: RunTlsHandshakeAsync's first statement hands the blocking work to
        // RudpDtlsHandshake's own long-running thread, so the previous dedicated wrapper thread here
        // only added a second OS thread per handshake for the few instructions before that await
        // (COM-PERF-003).
        _ = RunTlsHandshakeAsync(channel, transport);
    }

    /// <summary>Logs at most once per second — every other flood path throttles the same way.</summary>
    private void TraceRejectionThrottled()
    {
        long now = Stopwatch.GetTimestamp() / (Stopwatch.Frequency / 1000); // milliseconds, netstandard2.1
        long last = Volatile.Read(ref _lastHandshakeRejectLogMs);
        if (now - last < 1000 || Interlocked.CompareExchange(ref _lastHandshakeRejectLogMs, now, last) != last)
        {
            return;
        }

        Trace.TraceWarning("RUDP TLS handshake rejected — MaxConcurrentHandshakes reached; the peer was disconnected (throttled: at most one line per second).");
    }

    /// <summary>
    /// Runs one admitted DTLS handshake — on success the wrapped channel is delivered; on
    /// failure/timeout the connection is torn down and the permit is released.
    /// </summary>
    private async Task RunTlsHandshakeAsync(RudpMessageChannel channel, RudpDtlsTransport transport)
    {
        long startTimestamp = Stopwatch.GetTimestamp();
        try
        {
            Org.BouncyCastle.Tls.DtlsTransport dtls;
            try
            {
                dtls = await RudpDtlsHandshake.RunAsync(transport, _tls!, _isServer).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Trace.TraceError($"RUDP TLS handshake failed — tearing down the connection: {e}");
                CommunicationMetrics.RecordHandshakeFailed("dtls_handshake", CommunicationMetrics.TransportRudp);
                CommunicationMetrics.RecordHandshakeDuration(
                    CommunicationMetrics.ElapsedMilliseconds(startTimestamp), CommunicationMetrics.TransportRudp);
                if (_isServer)
                {
                    CommunicationMetrics.RecordConnectRejected("dtls_handshake", CommunicationMetrics.TransportRudp);
                }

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
            CommunicationMetrics.RecordHandshakeDuration(
                CommunicationMetrics.ElapsedMilliseconds(startTimestamp), CommunicationMetrics.TransportRudp);
            DeliverAccepted(new RudpTlsChannel(channel, transport, dtls, _tls!.MaxReassembledMessageLength));
        }
        finally
        {
            _handshakeGate.Release(); // the gate is never disposed, so this cannot throw
        }
    }

    public void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
    {
        Volatile.Write(ref _pollEvents, 1);

        if (_channels.TryGetValue(peer.Id, out RudpMessageChannel? channel))
        {
            ReleaseChannel(channel, MapDisconnectReason(disconnectInfo.Reason));
            return;
        }

        if (_isServer)
        {
            // R15 — the peer vanished after its connection request was accepted but before it
            // became a channel, so the slot reserved by OnConnectionRequest is still held. The
            // channel path (ReleaseChannel) and this path are mutually exclusive: a peer either
            // has a channel, or holds only a reservation, never both.
            if (_reservedSlots.TryRemove(peer.Id, out _))
            {
                ReturnReservedSlot();
                ReleasePeerAddress(peer.Id); // tied to the reservation so a late event for a reused peer id cannot steal the new peer's booking (R4)
            }

            return;
        }

        PeerFailed?.Invoke(); // disconnected before becoming a channel — client connect failure
    }

    public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
    {
        Volatile.Write(ref _pollEvents, 1);

        try
        {
            if (_channels.TryGetValue(peer.Id, out RudpMessageChannel? channel))
            {
                // The payload is valid only inside the callback (IMessageChannel contract) —
                // the pipeline copies into a pooled buffer right here and deserializes on its dispatch worker.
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
        Volatile.Write(ref _pollEvents, 1);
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

    /// <summary>Mutable counter behind one address's booking count — the dictionary key is the address, the value must be mutable for Interlocked (R4).</summary>
    private sealed class PerIpCounter
    {
        internal int Count;
    }
}
