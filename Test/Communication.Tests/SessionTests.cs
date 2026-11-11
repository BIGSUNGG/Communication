using Communication.Shared.Connection;
using Communication.Shared.Messages;
using Xunit;

namespace Communication.Tests;

public class SessionTests
{
    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        DateTime deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The condition was not satisfied in time.");
            }

            await Task.Delay(10);
        }
    }

    [Fact]
    public void NewSession_IsConnected()
    {
        var channel = new FakeByteChannel();
        using var session = new TestSession(channel, new StringConverter(), new RecordingHandler());

        Assert.True(session.IsConnected());
    }

    /// <summary>Replayed exactly once, immediately on subscription, even to late subscribers (subscribing after the disconnect) — blocks missing the disconnect due to subscription timing.</summary>
    [Fact]
    public void Disconnected_LateSubscriber_ReceivesOneTimeReplay()
    {
        var channel = new FakeByteChannel();
        var session = new TestSession(channel, new StringConverter(), new RecordingHandler());
        session.Dispose(); // Local disconnect — no subscriber at this point

        int fired = 0;
        DisconnectReason? observed = null;
        session.Disconnected += (_, e) =>
        {
            fired++;
            observed = e.Reason;
        };

        Assert.Equal(1, fired); // replayed immediately on subscription
        Assert.Equal(DisconnectReason.Local, observed);
    }

    /// <summary>The replay happens once per subscription — follows standard event semantics exactly (resubscribing is a new subscription, so it replays once more).</summary>
    [Fact]
    public void Disconnected_ReplayIsOncePerSubscription()
    {
        var channel = new FakeByteChannel();
        var session = new TestSession(channel, new StringConverter(), new RecordingHandler());
        session.Dispose();

        int fired = 0;
        EventHandler<DisconnectedEventArgs> late = (_, _) => fired++;
        session.Disconnected += late;
        Assert.Equal(1, fired); // first subscription — one replay

        session.Disconnected -= late;
        Assert.Equal(1, fired); // unsubscription does not undo an already-fired replay

        session.Disconnected += late; // resubscribe — replays once as a new subscription
        Assert.Equal(2, fired);
    }

    [Fact]
    public async Task Disconnect_RaisesLocalOnce_AndFaultsFurtherSends()
    {
        var channel = new FakeByteChannel();
        using var session = new TestSession(channel, new StringConverter(), new RecordingHandler());

        int events = 0;
        DisconnectReason? reason = null;
        session.Disconnected += (_, e) =>
        {
            events++;
            reason = e.Reason;
        };

        session.Disconnect(); // duplicate ignored
        session.Disconnect();

        Assert.Equal(1, events);
        Assert.Equal(DisconnectReason.Local, reason);
        Assert.False(session.IsConnected());

        await Assert.ThrowsAsync<InvalidOperationException>(() => session.SendAsync("x"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.SendAndFlushAsync("y"));
    }

    [Fact]
    public async Task RemoteEof_RaisesRemoteDisconnect()
    {
        var channel = new FakeByteChannel();
        using var session = new TestSession(channel, new StringConverter(), new RecordingHandler());

        DisconnectReason? reason = null;
        session.Disconnected += (_, e) => reason = e.Reason;

        channel.Complete();
        await WaitUntilAsync(() => reason != null);

        Assert.Equal(DisconnectReason.Remote, reason);
        Assert.False(session.IsConnected());
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.SendAsync("x"));
    }

    [Fact]
    public void Dispose_CountsAsLocalDisconnect()
    {
        var channel = new FakeByteChannel();
        var session = new TestSession(channel, new StringConverter(), new RecordingHandler());

        DisconnectReason? reason = null;
        session.Disconnected += (_, e) => reason = e.Reason;

        session.Dispose();

        Assert.Equal(DisconnectReason.Local, reason);
        Assert.False(session.IsConnected());
    }

    [Fact]
    public async Task UnattachedSession_Send_FaultsTask_WithoutSynchronousThrow()
    {
        var channel = new FakeByteChannel();
        using var session = new UnattachedTestSession(channel);

        // The call itself does not throw; it returns a task completed with an exception.
        Task send = session.SendAsync("x");
        await Assert.ThrowsAsync<InvalidOperationException>(() => send);

        Task flush = session.SendAndFlushAsync("y");
        await Assert.ThrowsAsync<InvalidOperationException>(() => flush);

        Assert.False(session.IsConnected());
    }

    [Fact]
    public void ThrowingDisconnectedSubscriber_DoesNotBlockOthers()
    {
        var channel = new FakeByteChannel();
        using var session = new TestSession(channel, new StringConverter(), new RecordingHandler());

        bool secondCalled = false;
        session.Disconnected += (_, _) => throw new InvalidOperationException("subscriber exploded");
        session.Disconnected += (_, _) => secondCalled = true;

        session.Disconnect();

        Assert.True(secondCalled); // a throwing subscriber must not skip the rest
    }

    /// <summary>
    /// R14 pin: a subscriber that adds *while* the disconnect transition runs must still be
    /// notified exactly once. Before the fix the flag flipped before the replay arguments were
    /// published, so a subscriber landing in that window registered nothing and never fired.
    /// </summary>
    [Fact]
    public async Task Disconnected_ConcurrentSubscribe_DuringDisconnect_IsNeverLost()
    {
        const int iterations = 200;

        for (int i = 0; i < iterations; i++)
        {
            var channel = new FakeByteChannel();
            using var session = new TestSession(channel, new StringConverter(), new RecordingHandler());

            int fired = 0;
            using Barrier start = new(participantCount: 2);

            Task subscribe = Task.Run(() =>
            {
                start.SignalAndWait();
                session.Disconnected += (_, _) => Interlocked.Increment(ref fired);
            });

            Task disconnect = Task.Run(() =>
            {
                start.SignalAndWait();
                session.Disconnect();
            });

            await Task.WhenAll(subscribe, disconnect).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(1, Volatile.Read(ref fired)); // neither lost (0) nor duplicated (2)
        }
    }
}

/// <summary>R22 pin: a session whose handler factory throws must dispose the channel it was given.</summary>
public class SessionConstructionFailureTests
{
    [Fact]
    public void TcpSession_HandlerFactoryThrows_DisposesChannel()
    {
        var channel = new FakeByteChannel();

        Assert.Throws<InvalidOperationException>(() =>
            new Communication.Network.TCP.TcpSession(channel, new StringConverter(), _ => throw new InvalidOperationException("factory boom")));

        Assert.False(channel.IsConnected, "the channel must be disposed when construction fails");
    }

    [Fact]
    public void IpcSession_HandlerFactoryThrows_DisposesChannel()
    {
        var channel = new FakeByteChannel();

        Assert.Throws<InvalidOperationException>(() =>
            new Communication.IPC.Stream.IpcSession(channel, new StringConverter(), _ => throw new InvalidOperationException("factory boom")));

        Assert.False(channel.IsConnected, "the channel must be disposed when construction fails");
    }
}
