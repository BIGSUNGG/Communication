using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;

namespace Communication.Network.RUDP;

/// <summary>
/// Per-remote-address token bucket for <b>connection attempts</b> — the rate axis next to the
/// concurrent per-address cap. A flood that connects and immediately drops keeps the slot count
/// low but churns bookings; this gate refuses the attempt before any slot is booked.
/// </summary>
/// <remarks>
/// Capacity is <c>ceil(attemptsPerSecond)</c> — the same burst derivation as the receive rate
/// limiter, so a sub-1/s rate still admits one attempt. Tokens refill continuously at the
/// configured rate. The bucket table is bounded: once <see cref="MaxTrackedAddresses"/> distinct
/// addresses are tracked, unseen addresses share one overflow bucket instead of growing the table
/// (connection requests carry an unauthenticated source address, so an unbounded table would be a
/// memory-exhaustion vector).
/// </remarks>
internal sealed class AttemptRateGate
{
    /// <summary>Upper bound on tracked addresses — beyond it, new addresses share the overflow bucket.</summary>
    internal const int MaxTrackedAddresses = 4096;

    private readonly double _capacity;
    private readonly double _refillPerTick;
    private readonly Func<long> _timestamp;
    private readonly ConcurrentDictionary<IPAddress, Bucket> _buckets = new();
    private readonly Bucket _overflow;

    /// <param name="attemptsPerSecond">Sustained attempt rate per address; must be finite and positive.</param>
    /// <param name="timestamp">Clock seam — ticks at <see cref="Stopwatch.Frequency"/> per second. Tests pass a fake clock.</param>
    internal AttemptRateGate(double attemptsPerSecond, Func<long>? timestamp = null)
    {
        _capacity = Math.Max(1, Math.Ceiling(attemptsPerSecond));
        _refillPerTick = attemptsPerSecond / Stopwatch.Frequency;
        _timestamp = timestamp ?? Stopwatch.GetTimestamp;
        _overflow = new Bucket(_capacity, _timestamp());
    }

    /// <summary>Number of per-address buckets held — the memory bound, exposed for tests.</summary>
    internal int TrackedAddresses => _buckets.Count;

    /// <summary>Takes one attempt token for <paramref name="address"/>; false means "refuse this attempt".</summary>
    internal bool TryAcquire(IPAddress address)
    {
        long now = _timestamp();
        Bucket bucket;
        if (_buckets.TryGetValue(address, out Bucket? existing))
        {
            bucket = existing;
        }
        else if (_buckets.Count >= MaxTrackedAddresses && !TryEvictIdle(now))
        {
            bucket = _overflow; // bounded table: a source-address flood cannot grow memory
        }
        else
        {
            bucket = _buckets.GetOrAdd(address, _ => new Bucket(_capacity, now));
        }

        lock (bucket)
        {
            double elapsed = now - bucket.LastTimestamp;
            if (elapsed > 0)
            {
                bucket.Tokens = Math.Min(_capacity, bucket.Tokens + elapsed * _refillPerTick);
                bucket.LastTimestamp = now;
            }

            if (bucket.Tokens < 1)
            {
                return false;
            }

            bucket.Tokens -= 1;
            return true;
        }
    }

    /// <summary>
    /// Drops one fully refilled bucket so a new address can have its own. A refilled bucket carries no
    /// information (its tokens are at capacity), so evicting it is lossless — and it keeps 4096 idle or
    /// spoofed addresses from forcing every later peer into the drained shared overflow bucket.
    /// </summary>
    private bool TryEvictIdle(long now)
    {
        foreach (KeyValuePair<IPAddress, Bucket> entry in _buckets)
        {
            Bucket candidate = entry.Value;
            lock (candidate)
            {
                double elapsed = now - candidate.LastTimestamp;
                double tokens = elapsed > 0
                    ? Math.Min(_capacity, candidate.Tokens + elapsed * _refillPerTick)
                    : candidate.Tokens;
                if (tokens >= _capacity)
                {
                    _buckets.TryRemove(entry.Key, out _);
                    return true;
                }
            }
        }

        return false;
    }

    private sealed class Bucket
    {
        internal Bucket(double tokens, long timestamp)
        {
            Tokens = tokens;
            LastTimestamp = timestamp;
        }

        internal double Tokens;
        internal long LastTimestamp;
    }
}
