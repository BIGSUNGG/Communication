using System.Diagnostics;
using System.Runtime.InteropServices;
using Communication.IPC.Stream;
using Communication.Shared.Channels;
using Communication.Shared.Connection;
using Communication.Shared.Messages;
using Communication.Shared.Sessions;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// Named-pipe loopback tests. Same collection as the other real-I/O tests to avoid
/// parallel-run interference. Multi-connection behaviors are Windows-guarded: Unix
/// System.IO.Pipes allows one active server instance per pipe name (documented platform note).
/// </summary>
[Collection("network-loopback")]
public class IpcStreamTests
{
    private static string NewPipeName() => $"ds-ipc-test-{Guid.NewGuid():N}";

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
    /// A pipe connection accepted with no <c>Accepted</c> subscriber is disposed so it cannot leak, and the
    /// drop leaves one throttled Trace line — the throwing-subscriber path already traced, this one was silent.
    /// </summary>
    [Fact]
    public async Task NoSubscriber_DisposesTheConnection_AndTracesTheDrop()
    {
        TraceCapture capture = new();
        Trace.Listeners.Add(capture); // global listener — removed in finally
        try
        {
            string pipeName = NewPipeName();
            using var listener = new IpcListener(pipeName);
            listener.Start(); // no Accepted subscriber on purpose

            var connector = new IpcConnector();
            Assert.True(await connector.ConnectAsync(pipeName, new IpcTransportOptions { ConnectTimeout = 5000 }));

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
        string pipeName = NewPipeName();
        using var listener = new IpcListener(pipeName);

        IpcSession? serverSession = null;
        EchoHandler? serverHandler = null;
        listener.Accepted += channel =>
            serverSession = new IpcSession(channel, new StringConverter(), session =>
            {
                serverHandler = new EchoHandler(session);
                return serverHandler;
            });
        listener.Start();

        var connector = new IpcConnector();
        bool connected = await connector.ConnectAsync(pipeName, new IpcTransportOptions { ConnectTimeout = 5000 });
        Assert.True(connected);

        EchoHandler? clientHandler = null;
        using var clientSession = new IpcSession(connector.Channel!, new StringConverter(), session =>
        {
            clientHandler = new EchoHandler(session);
            return clientHandler;
        });

        await clientSession.SendAndFlushAsync("ping");

        await WaitUntilAsync(() => serverHandler?.ReceivedCount == 1); // server received
        Assert.Equal("ping", Assert.IsType<string>(serverHandler!.Messages[0])); // content too — a count alone would miss corruption/misdelivery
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
    public async Task SubscribeAfterStart_ReceivesAcceptedChannels()
    {
        string pipeName = NewPipeName();
        using var listener = new IpcListener(pipeName);
        listener.Start();

        // Subscribe after Start — reading the latest subscriber is what delivers the channel.
        IByteChannel? acceptedChannel = null;
        listener.Accepted += channel => acceptedChannel = channel;

        var connector = new IpcConnector();
        Assert.True(await connector.ConnectAsync(pipeName, new IpcTransportOptions { ConnectTimeout = 5000 }));

        await WaitUntilAsync(() => acceptedChannel != null); // a stale-snapshot implementation would time out here

        connector.Channel!.Dispose();
        acceptedChannel!.Dispose();
    }

    /// <summary>
    /// A pipe server that does not exist blocks the client until the deadline, then the connect
    /// definitively fails — false, not an exception (same contract as the TCP connector).
    /// </summary>
    [Fact]
    public async Task Connect_ToNonexistentPipe_ReturnsFalse()
    {
        var connector = new IpcConnector();
        Assert.False(await connector.ConnectAsync(NewPipeName(), new IpcTransportOptions { ConnectTimeout = 500 }));
        Assert.Null(connector.Channel);
    }

    /// <summary>
    /// A failed retry must leave <c>Channel</c> null — a reconnection loop keying off
    /// <c>Channel != null</c> would otherwise reuse a stale disposed channel (documented contract:
    /// "null on failure", same as TCP).
    /// </summary>
    [Fact]
    public async Task Connect_FailedRetry_ClearsStaleChannel()
    {
        string pipeName = NewPipeName();
        var connector = new IpcConnector();

        using (var listener = new IpcListener(pipeName))
        {
            listener.Accepted += channel => channel.Dispose(); // disposed immediately without a session (connect establishment only)
            listener.Start();

            Assert.True(await connector.ConnectAsync(pipeName, new IpcTransportOptions { ConnectTimeout = 5000 }));
            Assert.NotNull(connector.Channel);
            connector.Channel!.Dispose();
        }

        // A failing retry with the same connector — no server on a fresh name + a short deadline.
        Assert.False(await connector.ConnectAsync(NewPipeName(), new IpcTransportOptions { ConnectTimeout = 500 }));
        Assert.Null(connector.Channel); // the previous connection's channel must not linger
    }

    [Fact]
    public async Task Connect_NullPipeName_ThrowsArgumentNullException()
    {
        // Argument validation throws rather than returning a quiet false — same contract as TCP/RUDP.
        var connector = new IpcConnector();
        await Assert.ThrowsAsync<ArgumentNullException>(() => connector.ConnectAsync(null!));
        Assert.Null(connector.Channel);
    }

    [Fact]
    public async Task Connect_Cancelled_ThrowsOperationCanceled()
    {
        var connector = new IpcConnector();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => connector.ConnectAsync(NewPipeName(), cancellationToken: cts.Token));
        Assert.Null(connector.Channel);
    }

    /// <summary>Option validation is enforced at set time (same contract as the TCP options).</summary>
    [Fact]
    public void Options_InvalidValues_ThrowArgumentOutOfRange()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new IpcTransportOptions { ConnectTimeout = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new IpcTransportOptions { ConnectTimeout = -1 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new IpcTransportOptions { MaxConnections = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new IpcTransportOptions { MaxConnections = -5 });
    }

    /// <summary>
    /// Stop then start resumes accepting (listener lifecycle). The previous connection's channel
    /// is disposed first so the test is meaningful on Unix too (single active instance per name).
    /// </summary>
    [Fact]
    public async Task Restart_AfterStop_AcceptsAgain()
    {
        string pipeName = NewPipeName();
        var listener = new IpcListener(pipeName);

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
            Assert.Equal(pipeName, listener.PipeName);

            var c1 = new IpcConnector();
            Assert.True(await c1.ConnectAsync(pipeName, new IpcTransportOptions { ConnectTimeout = 5000 }));
            await WaitUntilAsync(() =>
            {
                lock (accepted) return accepted.Count == 1;
            });
            Assert.Equal(1, listener.ActiveConnectionCount);

            c1.Channel!.Dispose();
            lock (accepted) accepted[0].Dispose();
            await WaitUntilAsync(() => listener.ActiveConnectionCount == 0);

            listener.Stop();
            listener.Start(); // restart — same pipe name, fresh accept loop.

            var c2 = new IpcConnector();
            Assert.True(await c2.ConnectAsync(pipeName, new IpcTransportOptions { ConnectTimeout = 5000 }));
            await WaitUntilAsync(() =>
            {
                lock (accepted) return accepted.Count == 2;
            });
            Assert.Equal(1, listener.ActiveConnectionCount);

            c2.Channel!.Dispose();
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

    /// <summary>
    /// Over-cap connections are closed right after accept and never surface via
    /// <c>Accepted</c>; a freed slot lets accepting continue. Windows-only: Unix pipes allow
    /// one active server instance per name, so concurrent accept testing is a Windows capability.
    /// (Runtime guard instead of Xunit.SkippableFact — the extra package for one test isn't worth it.)
    /// </summary>
    [Fact]
    public async Task MaxConnections_OverLimitConnection_IsRejectedImmediately()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return; // Unix: one active instance per pipe name — multi-connection accept is a Windows capability (documented platform note).
        }

        string pipeName = NewPipeName();
        using var listener = new IpcListener(pipeName);

        var accepted = new List<IByteChannel>();
        listener.Accepted += channel =>
        {
            lock (accepted)
            {
                accepted.Add(channel);
            }
        };
        listener.Start(new IpcTransportOptions { MaxConnections = 2 });

        // Up to the cap (2), connections are accepted.
        var c1 = new IpcConnector();
        var c2 = new IpcConnector();
        Assert.True(await c1.ConnectAsync(pipeName, new IpcTransportOptions { ConnectTimeout = 5000 }));
        Assert.True(await c2.ConnectAsync(pipeName, new IpcTransportOptions { ConnectTimeout = 5000 }));
        await WaitUntilAsync(() =>
        {
            lock (accepted) return accepted.Count == 2;
        });
        Assert.Equal(2, listener.ActiveConnectionCount);

        // Over-cap connection — the server closes it right after accept (the read ends with 0).
        var c3 = new IpcConnector();
        Assert.True(await c3.ConnectAsync(pipeName, new IpcTransportOptions { ConnectTimeout = 5000 }));
        byte[] buffer = new byte[16];
        int read = await c3.Channel!.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, read); // server-side close — connection rejected.
        Assert.Equal(2, listener.ActiveConnectionCount); // the cap count is unchanged.
        lock (accepted) Assert.Equal(2, accepted.Count); // rejected connections are never delivered to Accepted.

        // Slot reclaim — after a channel Dispose, accepts work again.
        lock (accepted) accepted[0].Dispose();
        await WaitUntilAsync(() => listener.ActiveConnectionCount == 1);

        var c4 = new IpcConnector();
        Assert.True(await c4.ConnectAsync(pipeName, new IpcTransportOptions { ConnectTimeout = 5000 }));
        await WaitUntilAsync(() =>
        {
            lock (accepted) return accepted.Count == 3;
        });
        Assert.Equal(2, listener.ActiveConnectionCount);

        c1.Channel?.Dispose();
        c2.Channel?.Dispose();
        c3.Channel?.Dispose();
        c4.Channel?.Dispose();
        lock (accepted)
        {
            foreach (IByteChannel channel in accepted)
            {
                channel.Dispose();
            }
        }
    }

    /// <summary>
    /// The connect timeout defaults to 5 seconds (R26): an absent pipe fails the connect instead of
    /// blocking forever, so a reconnection loop cannot pin a thread-pool thread per attempt. No
    /// options object is passed — the default must apply to the plain overload too.
    /// </summary>
    [Fact]
    public async Task Connect_AbsentPipe_FailsWithinTimeout()
    {
        Assert.Equal(IpcTransportOptions.DefaultConnectTimeoutMs, new IpcTransportOptions().ConnectTimeout);

        var connector = new IpcConnector();
        DateTime started = DateTime.UtcNow;
        bool connected = await connector.ConnectAsync(NewPipeName())
            .WaitAsync(TimeSpan.FromSeconds(15)); // generous: a missing default timeout would hang here rather than fail
        TimeSpan elapsed = DateTime.UtcNow - started;

        Assert.False(connected);
        Assert.Null(connector.Channel);
        Assert.True(elapsed < TimeSpan.FromSeconds(10),
            $"The absent-pipe connect took {elapsed} — the default ConnectTimeout was not applied (an unbounded wait would hang)");
    }

    /// <summary>
    /// Listener options default to the safe side without capping concurrency (R19): only the
    /// creator's account may connect (<see cref="IpcListenerOptions.CurrentUserOnly"/>) and the
    /// instance budget stays unbounded, because netstandard2.1 has no
    /// <c>PipeOptions.FirstPipeInstance</c> and a cap of 1 would serialize a multi-client server.
    /// </summary>
    [Fact]
    public void ListenerOptions_Defaults_AreCurrentUserOnlyAndUnbounded()
    {
        var options = new IpcListenerOptions();

        Assert.True(options.CurrentUserOnly);
        Assert.Equal(IpcListenerOptions.UnboundedInstances, options.MaxInstances);
        Assert.Throws<ArgumentOutOfRangeException>(() => options.MaxInstances = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => options.MaxInstances = -2);
    }

    /// <summary>
    /// Two listeners must not serve one pipe name — the OS hands each client to any instance, so
    /// a client could not tell which server answered (R19, round-2 review). The claim is a per-user
    /// lock file (<c>FileShare.None</c>), so it also holds on Unix where netstandard2.1 has no
    /// <c>PipeOptions.FirstPipeInstance</c>, and <see cref="IpcListener.Stop"/> releases it again.
    /// </summary>
    [Fact]
    public async Task MaxInstances_OneConnectionAtATime_AndTheNextIsAcceptedAfterRelease()
    {
        if (!OperatingSystem.IsWindows())
        {
            // The instance budget is a Windows named-pipe concept; Unix caps a name at one instance anyway.
            return;
        }

        string pipeName = NewPipeName();
        var accepted = new System.Collections.Concurrent.ConcurrentQueue<IByteChannel>();
        using var listener = new IpcListener(pipeName, new IpcListenerOptions { MaxInstances = 1 });
        listener.Accepted += accepted.Enqueue;
        listener.Start();

        var first = new IpcConnector();
        Assert.True(await first.ConnectAsync(pipeName, new IpcTransportOptions { ConnectTimeout = 5000 }));
        await WaitUntilAsync(() => accepted.Count == 1);

        // The single instance is taken: the second client must wait, not be served.
        var second = new IpcConnector();
        Task<bool> secondConnect = second.ConnectAsync(pipeName, new IpcTransportOptions { ConnectTimeout = 8000 });
        await Task.Delay(300);
        Assert.False(secondConnect.IsCompleted);
        Assert.Single(accepted);

        // Releasing the first connection returns the instance — the waiting client then connects,
        // which also proves an instance can be re-created for the same name after all were released.
        first.Channel!.Dispose();
        accepted.TryDequeue(out IByteChannel? firstServer);
        firstServer!.Dispose();

        Assert.True(await secondConnect.WaitAsync(TimeSpan.FromSeconds(5)));
        await WaitUntilAsync(() => accepted.Count == 1);
        second.Channel!.Dispose();
    }

    /// <summary>
    /// COM-SEC-004: the claim set lives under the shared temp root (/tmp is 1777), so on Unix the
    /// directory must be owner-only and the claim file 0600 — the umask default (0755/0644) exposes
    /// which pipes are served and lets another local account pre-create a lock file to make Start
    /// fail forever (local DoS). Windows %TEMP% is already per-user, so its behavior is unchanged.
    /// (Runtime guard instead of Xunit.SkippableFact — same reason as the UDS platform test.)
    /// </summary>
    [Fact]
    public void NameClaim_OnUnix_IsOwnerOnly_AndTightensAPreExistingClaim()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string pipeName = NewPipeName();
        string claimPath = IpcListener.ClaimPath(pipeName);

        // Simulate the state an older build (or the operator's umask) left behind: 0755/0644.
        const UnixFileMode directoryMode =
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        const UnixFileMode fileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        Directory.CreateDirectory(IpcListener.ClaimDirectory);
        File.SetUnixFileMode(IpcListener.ClaimDirectory, directoryMode);
        File.WriteAllText(claimPath, string.Empty);
        File.SetUnixFileMode(claimPath, fileMode);

        using var listener = new IpcListener(pipeName);
        listener.Start();
        try
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(IpcListener.ClaimDirectory));
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(claimPath));
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public void SecondListener_OnTheSamePipeName_FailsToStart_AndTheNameIsFreeAfterStop()
    {
        string pipeName = NewPipeName();
        using var first = new IpcListener(pipeName);
        first.Start();

        using (var second = new IpcListener(pipeName))
        {
            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => second.Start());
            Assert.Contains("already served by another listener", error.Message);
        }

        first.Stop();

        using var reused = new IpcListener(pipeName);
        reused.Start();
        Assert.Equal(pipeName, reused.PipeName);
    }

    /// <summary>Starting twice fails loudly (same contract as the TCP listener).</summary>
    [Fact]
    public void StartTwice_ThrowsInvalidOperationException()
    {
        string pipeName = NewPipeName();
        using var listener = new IpcListener(pipeName);
        listener.Start();
        Assert.Throws<InvalidOperationException>(() => listener.Start());
    }

    /// <summary>A listener constructor takes the pipe name; null is rejected.</summary>
    [Fact]
    public void Listener_NullPipeName_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new IpcListener(null!));
    }

}
