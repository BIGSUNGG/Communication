using System.Diagnostics;
using Communication.Shared.Sessions;

namespace Sandbox.Chat;

/// <summary>
/// Per-recipient token bucket for the chat server's broadcast path.
/// <para>
/// One inbound chat message fans out to every other peer in the room, so a client sending at rate R makes
/// the server send at R × (room size − 1). Without an outbound cap, a single client amplifies its traffic by
/// the room size against the server's send budget — a cheap way to saturate a busy room. This bucket caps
/// how fast the server sends to <b>each recipient</b>; excess broadcasts are dropped for that recipient
/// (the connection stays up) and counted in <see cref="DroppedCount"/>.
/// </para>
/// </summary>
public sealed class BroadcastRateLimiter
{
    /// <summary>Default sustained rate per recipient: 20 broadcasts per second (one per 50ms).</summary>
    public const double DefaultPermitsPerSecond = 20;

    private readonly double _permitsPerSecond;
    private readonly double _burst;
    private readonly Func<long> _timestamp;
    private readonly object _gate = new();
    private readonly Dictionary<ISession, Bucket> _buckets = new();
    private long _dropped;

    /// <param name="permitsPerSecond">Sustained permits per second for each recipient. Must be finite and greater than zero.</param>
    /// <param name="burst">Bucket capacity (messages that may go out back-to-back). Defaults to one second of permits.</param>
    /// <param name="timestampProvider">Monotonic clock source (Stopwatch ticks). Injectable so callers can run deterministic time.</param>
    public BroadcastRateLimiter(double permitsPerSecond = DefaultPermitsPerSecond, double? burst = null, Func<long>? timestampProvider = null)
    {
        if (!(permitsPerSecond > 0) || double.IsInfinity(permitsPerSecond))
        {
            throw new ArgumentOutOfRangeException(nameof(permitsPerSecond), permitsPerSecond, "The rate must be a finite value greater than zero.");
        }

        double capacity = burst ?? Math.Max(1, permitsPerSecond);
        if (!(capacity >= 1) || double.IsInfinity(capacity))
        {
            throw new ArgumentOutOfRangeException(nameof(burst), burst, "The burst must be at least one permit.");
        }

        _permitsPerSecond = permitsPerSecond;
        _burst = capacity;
        _timestamp = timestampProvider ?? Stopwatch.GetTimestamp;
    }

    /// <summary>Broadcasts dropped for rate limiting since construction (or the last <see cref="Reset"/>).</summary>
    public long DroppedCount => Interlocked.Read(ref _dropped);

    /// <summary>Takes one permit for <paramref name="recipient"/>. False means this broadcast must be dropped for it.</summary>
    public bool TryAcquire(ISession recipient)
    {
        ArgumentNullException.ThrowIfNull(recipient);

        long now = _timestamp();
        lock (_gate)
        {
            if (!_buckets.TryGetValue(recipient, out Bucket? bucket))
            {
                bucket = new Bucket(_burst, now);
                _buckets[recipient] = bucket;
            }
            else
            {
                bucket.Refill(now, _permitsPerSecond, _burst);
            }

            if (bucket.Tokens < 1)
            {
                Interlocked.Increment(ref _dropped);
                return false;
            }

            bucket.Tokens -= 1;
            return true;
        }
    }

    /// <summary>Drops a recipient's bucket — call when the recipient leaves so the limiter does not retain sessions.</summary>
    public void Forget(ISession recipient)
    {
        lock (_gate)
        {
            _buckets.Remove(recipient);
        }
    }

    /// <summary>Clears all buckets and the drop counter (sandbox reset / load test start).</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _buckets.Clear();
            Interlocked.Exchange(ref _dropped, 0);
        }
    }

    /// <summary>One recipient's bucket. Guarded by the limiter's lock — not thread-safe on its own.</summary>
    private sealed class Bucket
    {
        public Bucket(double tokens, long timestamp)
        {
            Tokens = tokens;
            Timestamp = timestamp;
        }

        public double Tokens { get; set; }

        public long Timestamp { get; set; }

        public void Refill(long now, double permitsPerSecond, double burst)
        {
            double elapsedSeconds = (now - Timestamp) / (double)Stopwatch.Frequency;
            if (elapsedSeconds > 0)
            {
                Tokens = Math.Min(burst, Tokens + (elapsedSeconds * permitsPerSecond));
                Timestamp = now;
            }
        }
    }
}
