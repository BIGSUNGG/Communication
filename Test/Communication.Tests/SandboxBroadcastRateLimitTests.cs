using Communication.Shared.Channels;
using Communication.Shared.Connection;
using Communication.Shared.Messages;
using Communication.Shared.Sessions;
using Sandbox.Chat;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// Broadcast amplification guard (sandbox item 7): one inbound chat message fans out to every peer, so the
/// server caps how fast it sends to each recipient. A client that floods the room must not be able to make
/// the server's outbound rate grow with the room size.
/// </summary>
public class SandboxBroadcastRateLimitTests
{
    /// <summary>Recipient stub — records sends, always "connected" unless disconnected.</summary>
    private sealed class FakeSession : ISession
    {
        private readonly List<object> _sent = new();
        private bool _connected = true;

        public int SentCount
        {
            get
            {
                lock (_sent)
                {
                    return _sent.Count;
                }
            }
        }

        public Task SendAsync(object message)
        {
            lock (_sent)
            {
                _sent.Add(message);
            }

            return Task.CompletedTask;
        }

        public Task SendAsync(object message, SendOptions? options) => SendAsync(message);

        public Task SendAndFlushAsync(object message, SendOptions? options = null, CancellationToken cancellationToken = default)
            => SendAsync(message);

        public void Disconnect() => _connected = false;

        public bool IsConnected() => _connected;

        public event EventHandler<DisconnectedEventArgs>? Disconnected
        {
            add { }
            remove { }
        }

        public void Dispose() => _connected = false;
    }

    /// <summary>Deterministic clock in Stopwatch ticks — token refill is tested without sleeping.</summary>
    private sealed class ManualClock
    {
        public long Now { get; private set; }

        public void Advance(TimeSpan span) => Now += (long)(span.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
    }

    private static BroadcastRateLimiter Limiter(ManualClock clock, double permitsPerSecond, double burst)
        => new(permitsPerSecond, burst, () => clock.Now);

    [Fact]
    public void TryAcquire_AllowsBurst_ThenDropsUntilRefill()
    {
        var clock = new ManualClock();
        BroadcastRateLimiter limiter = Limiter(clock, permitsPerSecond: 2, burst: 2);
        var recipient = new FakeSession();

        Assert.True(limiter.TryAcquire(recipient));
        Assert.True(limiter.TryAcquire(recipient));
        Assert.False(limiter.TryAcquire(recipient)); // burst exhausted at the same instant
        Assert.Equal(1, limiter.DroppedCount);

        clock.Advance(TimeSpan.FromMilliseconds(500)); // 2 permits/s → one permit per 500ms
        Assert.True(limiter.TryAcquire(recipient));
        Assert.False(limiter.TryAcquire(recipient));
        Assert.Equal(2, limiter.DroppedCount);
    }

    [Fact]
    public void Refill_IsCappedAtBurst_SoIdleTimeCannotBankUnboundedPermits()
    {
        var clock = new ManualClock();
        BroadcastRateLimiter limiter = Limiter(clock, permitsPerSecond: 2, burst: 2);
        var recipient = new FakeSession();

        Assert.True(limiter.TryAcquire(recipient));
        Assert.True(limiter.TryAcquire(recipient));
        clock.Advance(TimeSpan.FromSeconds(30)); // far more than the burst

        Assert.True(limiter.TryAcquire(recipient));
        Assert.True(limiter.TryAcquire(recipient));
        Assert.False(limiter.TryAcquire(recipient)); // an idle period banks nothing beyond the burst
    }

    [Fact]
    public void TryAcquire_BucketsArePerRecipient()
    {
        var clock = new ManualClock();
        BroadcastRateLimiter limiter = Limiter(clock, permitsPerSecond: 1, burst: 1);
        var flooded = new FakeSession();
        var quiet = new FakeSession();

        Assert.True(limiter.TryAcquire(flooded));
        Assert.False(limiter.TryAcquire(flooded)); // one recipient is capped...
        Assert.True(limiter.TryAcquire(quiet));    // ...and must not cap another
    }

    [Fact]
    public void Forget_ReleasesTheRecipientBucket()
    {
        var clock = new ManualClock();
        BroadcastRateLimiter limiter = Limiter(clock, permitsPerSecond: 1, burst: 1);
        var recipient = new FakeSession();

        Assert.True(limiter.TryAcquire(recipient));
        Assert.False(limiter.TryAcquire(recipient));

        limiter.Forget(recipient);
        Assert.True(limiter.TryAcquire(recipient)); // a rejoining recipient starts with a fresh burst
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void Constructor_RejectsNonPositiveOrNonFiniteRate(double permitsPerSecond)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new BroadcastRateLimiter(permitsPerSecond));
    }

    [Fact]
    public void Constructor_RejectsBurstBelowOne()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new BroadcastRateLimiter(permitsPerSecond: 10, burst: 0.5));
    }

    /// <summary>
    /// The broadcast path itself: with a frozen clock and a one-permit burst, the first broadcast reaches
    /// both peers and the second reaches neither — the amplification guard is wired into the send loop, not
    /// just available as a standalone type.
    /// </summary>
    [Fact]
    public void Broadcast_AppliesThePerRecipientLimitInTheSendLoop()
    {
        var sender = new FakeSession();
        var first = new FakeSession();
        var second = new FakeSession();
        BroadcastRateLimiter previous = ChatHandler.BroadcastLimit;
        try
        {
            ChatHandler.BroadcastLimit = new BroadcastRateLimiter(permitsPerSecond: 1, burst: 1, timestampProvider: () => 0);
            ChatHandler.Join(sender);
            ChatHandler.Join(first);
            ChatHandler.Join(second);
            var message = new ChatMessage { Sender = "flooder", Text = "spam" };

            Assert.Equal(2, ChatHandler.Broadcast(message, sender)); // one send per peer
            Assert.Equal(0, ChatHandler.Broadcast(message, sender)); // frozen clock → both recipients capped
            Assert.Equal(2, ChatHandler.DroppedBroadcasts);

            Assert.Equal(1, first.SentCount);
            Assert.Equal(1, second.SentCount);
            Assert.Equal(0, sender.SentCount); // the sender is excluded (no echo)
        }
        finally
        {
            ChatHandler.Leave(sender);
            ChatHandler.Leave(first);
            ChatHandler.Leave(second);
            ChatHandler.BroadcastLimit = previous;
        }
    }
}
