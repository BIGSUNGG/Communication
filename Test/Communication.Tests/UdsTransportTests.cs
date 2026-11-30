using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.InteropServices;
using Communication.IPC.Stream;
using Communication.Shared.Channels;
using Communication.Shared.Connection;
using Communication.Shared.Messages;
using Communication.Shared.Observability;
using Communication.Shared.Sessions;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// Unix-domain-socket transport loopback tests. Same collection as the other real-I/O tests to avoid
/// parallel-run interference. File-permission and peer-credential checks are Unix-only: Windows
/// AF_UNIX has neither, so those tests return there (the platform note is documented on the types).
/// </summary>
[Collection("network-loopback")]
public class UdsTransportTests
{
    private static string NewSocketPath() =>
        // Short path — sun_path is at most 108 bytes and the user temp directory is already long.
        Path.Combine(Path.GetTempPath(), "dsc-" + Guid.NewGuid().ToString("N").Substring(0, 12) + ".sock");

    /// <summary>
    /// Windows AF_UNIX has no file mode, so the listener refuses to bind until the application accepts that
    /// only the parent directory ACL bounds who can connect (COM-SEC-003). These tests are that application.
    /// </summary>
    private static UdsListener NewListener(string socketPath, UdsListenerOptions? options = null)
    {
        options ??= new UdsListenerOptions();
        options.AllowAnyLocalUser = true;
        return new UdsListener(socketPath, options);
    }

    /// <summary>
    /// A connection accepted with no <c>Accepted</c> subscriber is disposed so it cannot leak, and the drop
    /// leaves one throttled Trace line — the throwing-subscriber path already traced, this one was silent.
    /// </summary>
    [Fact]
    public async Task NoSubscriber_DisposesTheConnection_AndTracesTheDrop()
    {
        string socketPath = NewSocketPath();
        TraceCapture capture = new();
        Trace.Listeners.Add(capture); // global listener — removed in finally
        try
        {
            using var listener = NewListener(socketPath);
            listener.Start(); // no Accepted subscriber on purpose

            var connector = new UdsConnector();
            Assert.True(await connector.ConnectAsync(socketPath, new IpcTransportOptions { ConnectTimeout = 5000 }));

            await WaitUntilAsync(() => capture.Messages.Any(m => m.Contains("no Accepted subscriber", StringComparison.Ordinal)));
            Assert.Contains(capture.Messages, m => m.Contains("no Accepted subscriber", StringComparison.Ordinal));
            connector.Channel?.Dispose();
        }
        finally
        {
            Trace.Listeners.Remove(capture);
        }
    }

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
                _ = Session.SendAsync("pong");
            }
        }
    }

    /// <summary>Captures "Communication" meter measurements so the ipc transport tag can be asserted.</summary>
    private sealed class IpcMetricCollector : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentQueue<(string Instrument, Dictionary<string, string> Tags)> _samples = new();

        public IpcMetricCollector()
        {
            _ = CommunicationMetrics.ActivitySource; // force the meter's static initialization before Start
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == CommunicationMetrics.Name)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) => Record(instrument.Name, tags));
            _listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) => Record(instrument.Name, tags));
            _listener.Start();
        }

        /// <summary>Whether the instrument was measured with <c>transport=ipc</c>.</summary>
        public bool Any(string instrument) =>
            _samples.Any(s => s.Instrument == instrument
                && s.Tags.TryGetValue(CommunicationMetrics.TransportTag, out string? transport)
                && transport == CommunicationMetrics.TransportIpc);

        public void Dispose() => _listener.Dispose();

        private void Record(string instrument, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            Dictionary<string, string> dictionary = new(StringComparer.Ordinal);
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                dictionary[tag.Key] = tag.Value?.ToString() ?? string.Empty;
            }

            _samples.Enqueue((instrument, dictionary));
        }
    }

    /// <summary>Mirrors every message — the large-frame path must survive the round trip unchanged.</summary>
    private sealed class MirrorHandler : MessageHandler
    {
        public MirrorHandler(ISession session)
            : base(session)
        {
            Register<string>(message => _ = Session.SendAsync(message));
        }
    }

    [Fact]
    public async Task Uds_EchoRoundtrip_DisconnectPropagates()
    {
        string socketPath = NewSocketPath();
        try
        {
            using var listener = NewListener(socketPath);
            IpcSession? serverSession = null;
            EchoHandler? serverHandler = null;
            var serverDisconnected = new TaskCompletionSource<DisconnectReason>(TaskCreationOptions.RunContinuationsAsynchronously);
            listener.Accepted += channel =>
                serverSession = new IpcSession(channel, new StringConverter(), session =>
                {
                    EchoHandler handler = new(session);
                    serverHandler = handler;
                    session.Disconnected += (_, e) => serverDisconnected.TrySetResult(e.Reason);
                    return handler;
                });
            listener.Start();

            var connector = new UdsConnector();
            Assert.True(await connector.ConnectAsync(socketPath));
            Assert.NotNull(connector.Channel);

            EchoHandler? clientHandler = null;
            using var clientSession = new IpcSession(connector.Channel!, new StringConverter(), session =>
            {
                clientHandler = new EchoHandler(session);
                return clientHandler;
            });

            await clientSession.SendAndFlushAsync("ping");

            await WaitUntilAsync(() => serverHandler?.ReceivedCount == 1);
            Assert.Equal("ping", Assert.IsType<string>(serverHandler!.Messages[0]));
            await WaitUntilAsync(() => clientHandler?.ReceivedCount == 1);
            Assert.Equal("pong", Assert.IsType<string>(clientHandler!.Messages[0]));

            clientSession.Disconnect(); // local disconnect → socket closes → the server observes Remote
            Assert.Equal(DisconnectReason.Remote, await serverDisconnected.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.False(serverSession!.IsConnected());
        }
        finally
        {
            TryDelete(socketPath);
        }
    }

    [Fact]
    public async Task Uds_LargeFrame_RoundtripsIntact()
    {
        string socketPath = NewSocketPath();
        try
        {
            using var listener = NewListener(socketPath);
            listener.Accepted += channel => _ = new IpcSession(channel, new StringConverter(), session => new MirrorHandler(session));
            listener.Start(new IpcTransportOptions { MaxConnections = 2 });

            var connector = new UdsConnector();
            Assert.True(await connector.ConnectAsync(socketPath));

            EchoHandler? clientHandler = null;
            using var clientSession = new IpcSession(connector.Channel!, new StringConverter(), session =>
            {
                clientHandler = new EchoHandler(session);
                return clientHandler;
            });

            string payload = new('x', 1024 * 1024); // 1 MiB — exercises multi-chunk framing over the socket
            await clientSession.SendAndFlushAsync(payload);

            await WaitUntilAsync(() => clientHandler?.ReceivedCount == 1, TimeSpan.FromSeconds(20));
            Assert.Equal(payload, Assert.IsType<string>(clientHandler!.Messages[0]));
        }
        finally
        {
            TryDelete(socketPath);
        }
    }

    [Fact]
    public async Task Uds_PathInUse_StartThrows_AndTheExistingServerKeepsWorking()
    {
        string socketPath = NewSocketPath();
        try
        {
            using var first = NewListener(socketPath);
            first.Accepted += channel => channel.Dispose();
            first.Start();

            using var second = NewListener(socketPath);
            Assert.Throws<InvalidOperationException>(() => second.Start());

            // The failed start must not have removed or unbound the live server's path.
            var connector = new UdsConnector();
            Assert.True(await connector.ConnectAsync(socketPath));
            connector.Channel!.Dispose();
            await WaitUntilAsync(() => first.ActiveConnectionCount == 0);

            first.Stop();
            if (!OperatingSystem.IsWindows())
            {
                Assert.False(File.Exists(socketPath)); // Stop deletes the socket file it bound
            }
        }
        finally
        {
            TryDelete(socketPath);
        }
    }

    [Fact]
    public void Uds_ExistingRegularFile_StartThrows_AndLeavesTheFileAlone()
    {
        string socketPath = NewSocketPath();
        File.WriteAllText(socketPath, "not a socket");
        try
        {
            using var listener = NewListener(socketPath);
            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => listener.Start());
            Assert.Contains("already exists", error.Message);
            Assert.True(File.Exists(socketPath)); // a failed start must not delete a file it did not create
        }
        finally
        {
            TryDelete(socketPath);
        }
    }

    [Fact]
    public async Task Uds_PermissionDenied_ConnectReturnsFalse()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // AF_UNIX on Windows exposes no socket file permission
        }

        if (GetEffectiveUserId() == 0)
        {
            return; // root ignores the file mode
        }

        string socketPath = NewSocketPath();
        try
        {
            using var listener = NewListener(socketPath, new UdsListenerOptions { SocketFilePermissions = 0 });
            listener.Start();

            var connector = new UdsConnector();
            Assert.False(await connector.ConnectAsync(socketPath, new IpcTransportOptions { ConnectTimeout = 2000 }));
            Assert.Null(connector.Channel);
        }
        finally
        {
            TryDelete(socketPath);
        }
    }

    /// <summary>
    /// COM-PERF-007: a completed connect must cancel the timeout delay, not leave its timer armed
    /// for the whole <c>ConnectTimeout</c> (the TCP connector's COM-PERF-001 fix, applied here).
    /// The seam is the only observable: functionally the extra timer is invisible.
    /// </summary>
    [Fact]
    public async Task Uds_Connect_ReleasesItsTimeoutTask()
    {
        string socketPath = NewSocketPath();
        var connector = new UdsConnector();
        try
        {
            using var listener = NewListener(socketPath);
            listener.Accepted += channel => channel.Dispose();
            listener.Start();

            Assert.True(await connector.ConnectAsync(socketPath, new IpcTransportOptions { ConnectTimeout = 60_000 }));
            Assert.NotNull(connector.LastConnectTimeoutTask);
            Assert.True(connector.LastConnectTimeoutTask!.IsCanceled,
                "a successful connect left its ConnectTimeout delay armed");
            connector.Channel!.Dispose();

            // The failed path must release it too (the connect task wins this race as well).
            Assert.False(await connector.ConnectAsync(socketPath + ".missing", new IpcTransportOptions { ConnectTimeout = 60_000 }));
            Assert.NotNull(connector.LastConnectTimeoutTask);
            Assert.True(connector.LastConnectTimeoutTask!.IsCanceled,
                "a failed connect left its ConnectTimeout delay armed");
        }
        finally
        {
            connector.Channel?.Dispose();
            TryDelete(socketPath);
        }
    }

    [Fact]
    public async Task Uds_ConnectToMissingPath_ReturnsFalse_ThenSucceedsAfterListen()
    {
        string socketPath = NewSocketPath();
        var connector = new UdsConnector();
        try
        {
            Assert.False(await connector.ConnectAsync(socketPath));
            Assert.Null(connector.Channel); // a failed attempt never leaves a stale channel behind

            using var listener = NewListener(socketPath);
            listener.Accepted += channel => channel.Dispose();
            listener.Start();

            Assert.True(await connector.ConnectAsync(socketPath));
            Assert.NotNull(connector.Channel);
            connector.Channel!.Dispose();
        }
        finally
        {
            connector.Channel?.Dispose();
            TryDelete(socketPath);
        }
    }

    [Fact]
    public void Uds_PathValidation_RejectsUnusablePaths()
    {
        Assert.Throws<ArgumentNullException>(() => new UdsListener(null!));
        Assert.Throws<ArgumentException>(() => new UdsListener(string.Empty));
        Assert.Throws<ArgumentException>(() => new UdsListener("bad\0path"));
        Assert.Throws<ArgumentException>(() => new UdsListener("bad\npath"));
        Assert.Throws<ArgumentException>(() => new UdsListener(Path.Combine(Path.GetTempPath(), new string('a', 200))));
    }

    [Fact]
    public async Task Uds_Connector_PathValidation_RejectsUnusablePaths()
    {
        var connector = new UdsConnector();
        await Assert.ThrowsAsync<ArgumentNullException>(() => connector.ConnectAsync(null!));
        await Assert.ThrowsAsync<ArgumentException>(() => connector.ConnectAsync("bad\0path"));
    }

    [Fact]
    public async Task Uds_MaxConnections_RejectsTheSecondConnection_AndTheSlotReturns()
    {
        string socketPath = NewSocketPath();
        try
        {
            using var listener = NewListener(socketPath);
            IByteChannel? accepted = null;
            listener.Accepted += channel => accepted = channel;
            listener.Start(new IpcTransportOptions { MaxConnections = 1 });

            var first = new UdsConnector();
            Assert.True(await first.ConnectAsync(socketPath));
            await WaitUntilAsync(() => accepted != null);

            var second = new UdsConnector();
            Assert.True(await second.ConnectAsync(socketPath)); // the kernel connect succeeds; the listener closes it
            await WaitUntilAsync(() => first.Channel is not null && second.Channel is not null);

            int read = await second.Channel!.ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, read); // closed immediately at the cap
            Assert.Equal(1, listener.ActiveConnectionCount);

            accepted!.Dispose(); // the cap slot returns when the accepted channel is released
            await WaitUntilAsync(() => listener.ActiveConnectionCount == 0);

            first.Channel!.Dispose();
            second.Channel!.Dispose();
        }
        finally
        {
            TryDelete(socketPath);
        }
    }

    [Fact]
    public async Task Uds_PeerCredentials_AcceptedUidHandsOff_OtherUidIsRejected()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // no peer credentials on Windows AF_UNIX (Start throws when the option is set — see below)
        }

        uint effectiveUserId = GetEffectiveUserId();
        string socketPath = NewSocketPath();
        try
        {
            using var listener = NewListener(socketPath, new UdsListenerOptions { RequiredPeerUserId = effectiveUserId });
            UdsSocketByteChannel? accepted = null;
            listener.Accepted += channel => accepted = (UdsSocketByteChannel)channel;
            listener.Start();

            var connector = new UdsConnector();
            Assert.True(await connector.ConnectAsync(socketPath));
            await WaitUntilAsync(() => accepted != null);
            Assert.True(accepted!.TryGetPeerCredentials(out UdsPeerCredentials peer));
            Assert.Equal(effectiveUserId, peer.UserId);
            connector.Channel!.Dispose();

            using var rejecting = NewListener(socketPath + ".other", new UdsListenerOptions { RequiredPeerUserId = effectiveUserId + 1 });
            rejecting.Start();
            var rejected = new UdsConnector();
            Assert.True(await rejected.ConnectAsync(socketPath + ".other"));
            int read = await rejected.Channel!.ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(0, read);
            Assert.Equal(0, rejecting.ActiveConnectionCount);
            rejected.Channel!.Dispose();
            TryDelete(socketPath + ".other");
        }
        finally
        {
            TryDelete(socketPath);
        }
    }

    [Fact]
    public void Uds_PeerCredentials_OnWindows_StartFailsClosed()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string socketPath = NewSocketPath();
        try
        {
            using (var rejected = NewListener(socketPath, new UdsListenerOptions { RequiredPeerUserId = 1 }))
            {
                PlatformNotSupportedException error = Assert.Throws<PlatformNotSupportedException>(() => rejected.Start());
                Assert.Contains("RequiredPeerUserId", error.Message);
                Assert.Equal(0, rejected.ActiveConnectionCount);
            }

            // The refused option is the policy, not the path: the same path starts when it is left unset.
            // (A refusal after bind would have left the path in use and failed this Start too.)
            using var listener = NewListener(socketPath);
            listener.Start();
            Assert.Equal(socketPath, listener.SocketPath);
        }
        finally
        {
            TryDelete(socketPath);
        }
    }

    [Fact]
    public async Task Uds_Metrics_JoinTheIpcTransportTag()
    {
        string socketPath = NewSocketPath();
        using IpcMetricCollector collector = new();
        try
        {
            using var listener = NewListener(socketPath);
            listener.Accepted += channel => _ = new IpcSession(channel, new StringConverter(), session => new EchoHandler(session));
            listener.Start();

            var connector = new UdsConnector();
            Assert.True(await connector.ConnectAsync(socketPath));

            EchoHandler? clientHandler = null;
            using var clientSession = new IpcSession(connector.Channel!, new StringConverter(), session =>
            {
                clientHandler = new EchoHandler(session);
                return clientHandler;
            });

            await clientSession.SendAndFlushAsync("ping");
            await WaitUntilAsync(() => clientHandler?.ReceivedCount == 1);

            // The claim under test: UDS joins the existing "Communication" meter as transport=ipc,
            // on connect, session and message instruments alike (no new instrument names).
            await WaitUntilAsync(() => collector.Any("communication.connect.attempts"));
            await WaitUntilAsync(() => collector.Any("communication.sessions.active"));
            await WaitUntilAsync(() => collector.Any("communication.messages.sent"));
            await WaitUntilAsync(() => collector.Any("communication.messages.received"));
        }
        finally
        {
            TryDelete(socketPath);
        }
    }

    [Fact]
    public void Uds_ListenerOptions_RejectInvalidPermissions()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new UdsListenerOptions { SocketFilePermissions = -1 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new UdsListenerOptions { SocketFilePermissions = 0x200 });
        Assert.Equal(0x180, new UdsListenerOptions().SocketFilePermissions); // 0600 default
        Assert.False(new UdsListenerOptions().AllowAnyLocalUser); // opt-in, never on by default
    }

    /// <summary>
    /// COM-SEC-003: on Windows the socket file has no mode, so the accounts that can connect are exactly
    /// those the parent directory ACL grants — invisible to the library. Start must therefore be fail-closed
    /// there until the application accepts that boundary, instead of inheriting whatever the path's ACL says.
    /// </summary>
    [Fact]
    public void Uds_Start_OnWindows_RequiresExplicitLocalUserOptIn()
    {
        string socketPath = NewSocketPath();
        using var listener = new UdsListener(socketPath);
        if (OperatingSystem.IsWindows())
        {
            Assert.Throws<PlatformNotSupportedException>(() => listener.Start());
            Assert.False(File.Exists(socketPath)); // refused before bind — nothing to clean up
        }

        using var optedIn = NewListener(socketPath);
        optedIn.Start(); // the acknowledged boundary, and the only path the other UDS tests use
        Assert.True(File.Exists(socketPath));
        TryDelete(socketPath);
    }

    /// <summary>Deletes a leftover socket file; a failure (open socket, Windows) must not fail the test.</summary>
    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
        }
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();
}
