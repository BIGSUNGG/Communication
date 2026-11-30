using System;
using System.Diagnostics;

namespace Communication.Shared.Messages;

/// <summary>Which bucket refused a received message.</summary>
internal enum ReceiveLimitResult
{
    /// <summary>Within both limits; the tokens were taken.</summary>
    Allowed,

    /// <summary>The message-per-second bucket had no token left.</summary>
    MessageLimit,

    /// <summary>The byte-per-second bucket had no token left for this frame.</summary>
    ByteLimit,
}

/// <summary>
/// The inbound rate limit of one pipeline (COM-F09). Not thread-safe by itself — the pipeline calls
/// it from its receive path (and, on the message-channel path, from the transport callback); the
/// buckets are guarded by <c>_gate</c> so both callers share one budget.
/// </summary>
internal sealed class ReceiveRateLimiter
{
    private readonly object _gate = new();
    private readonly TokenBucket? _messages;
    private readonly TokenBucket? _bytes;

    public ReceiveRateLimiter(ReceiveRateLimitOptions options)
    {
        if (options is null)
        {
            throw new ArgumentNullException(nameof(options));
        }

        if (options.MessagesPerSecond <= 0 && options.BytesPerSecond <= 0)
        {
            // A configured limit with no dimension would silently accept everything — refuse it.
            throw new ArgumentException(
                "A receive rate limit needs MessagesPerSecond or BytesPerSecond (both are 0).",
                nameof(options));
        }

        Policy = options.Policy;
        long now = Stopwatch.GetTimestamp();

        if (options.MessagesPerSecond > 0)
        {
            int burst = options.MessageBurst > 0
                ? options.MessageBurst
                : DerivedBurst(options.MessagesPerSecond);
            _messages = new TokenBucket(options.MessagesPerSecond, burst, now);
        }

        if (options.BytesPerSecond > 0)
        {
            // The budget is exposed as int (the decompression cap consumes it): saturate the bucket
            // instead of the cast, so a "practically unlimited" value above int.MaxValue cannot wrap
            // negative and nullify the cap (COM-ARCH-025).
            long burst = options.ByteBurst > 0 ? options.ByteBurst : options.BytesPerSecond;
            _bytes = new TokenBucket(options.BytesPerSecond, Math.Min(burst, int.MaxValue), now);
        }
    }

    public ReceiveLimitPolicy Policy { get; }

    /// <summary>
    /// Byte tokens still available (after refill). The pipeline bounds a compressed frame's
    /// decompression at this budget, so the CPU spent on decompression is paid for by the same
    /// bytes-per-second budget as the traffic itself (COM-SEC-002). <see cref="int.MaxValue"/> when
    /// the byte dimension is off.
    /// </summary>
    public int AvailableBytes
    {
        get
        {
            if (_bytes is null)
            {
                return int.MaxValue;
            }

            lock (_gate)
            {
                _bytes.Refill(Stopwatch.GetTimestamp());
                return (int)Math.Min(int.MaxValue, Math.Floor(_bytes.Available));
            }
        }
    }

    /// <summary>
    /// Charges the bytes a compressed frame produced beyond its wire size, so the frame is billed at
    /// its decompressed size. Returns <c>false</c> (taking nothing) when the budget cannot pay.
    /// </summary>
    public bool TryChargeAdditionalBytes(int extraBytes)
    {
        if (extraBytes <= 0 || _bytes is null)
        {
            return true;
        }

        lock (_gate)
        {
            _bytes.Refill(Stopwatch.GetTimestamp());
            if (!_bytes.Has(extraBytes))
            {
                return false;
            }

            _bytes.Take(extraBytes);
            return true;
        }
    }

    /// <summary>
    /// Refills both buckets and, when the message fits, takes its tokens. A refusal takes nothing, so
    /// a dropped flood does not drain the budget a later legitimate message needs.
    /// </summary>
    public ReceiveLimitResult TryAcquire(int payloadBytes)
    {
        long now = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            _messages?.Refill(now);
            _bytes?.Refill(now);

            if (_messages is not null && !_messages.Has(1))
            {
                return ReceiveLimitResult.MessageLimit;
            }

            if (_bytes is not null && !_bytes.Has(payloadBytes))
            {
                return ReceiveLimitResult.ByteLimit;
            }

            _messages?.Take(1);
            _bytes?.Take(payloadBytes);
            return ReceiveLimitResult.Allowed;
        }
    }

    private static int DerivedBurst(double ratePerSecond)
        => (int)Math.Min(int.MaxValue, Math.Max(1, Math.Ceiling(ratePerSecond)));
}

/// <summary>A token bucket refilled from <see cref="Stopwatch.GetTimestamp"/> elapsed time.</summary>
internal sealed class TokenBucket
{
    private readonly double _ratePerSecond;
    private readonly double _capacity;
    private double _tokens;
    private long _lastTimestamp;

    public TokenBucket(double ratePerSecond, double capacity, long timestamp)
    {
        _ratePerSecond = ratePerSecond;
        _capacity = capacity;
        _tokens = capacity; // start full: the first burst is allowed
        _lastTimestamp = timestamp;
    }

    /// <summary>Adds the tokens earned since the last refill, never past the capacity.</summary>
    public void Refill(long timestamp)
    {
        if (timestamp <= _lastTimestamp)
        {
            return;
        }

        double elapsedSeconds = (timestamp - _lastTimestamp) / (double)Stopwatch.Frequency;
        _tokens = Math.Min(_capacity, _tokens + (elapsedSeconds * _ratePerSecond));
        _lastTimestamp = timestamp;
    }

    public bool Has(double tokens) => _tokens >= tokens;

    /// <summary>The tokens currently in the bucket (refill first to get the value at this instant).</summary>
    public double Available => _tokens;

    public void Take(double tokens) => _tokens -= tokens;
}
