using System;

namespace Communication.Shared.Messages;

/// <summary>What a pipeline does with a message that exceeds the inbound rate limit.</summary>
public enum ReceiveLimitPolicy
{
    /// <summary>Drop the message, count it, and keep the connection (default).</summary>
    Drop,

    /// <summary>
    /// Disconnect the session with
    /// <see cref="Communication.Shared.Connection.DisconnectReason.RateLimit"/> — fail closed for peers
    /// that are flooding rather than merely spiking.
    /// </summary>
    Disconnect,
}

/// <summary>
/// Per-connection inbound rate limit (COM-F09): two token buckets — messages per second and bytes per
/// second — checked before a received message is deserialized. Both are off by default, so an
/// application that does not set <see cref="MessageQueueOptions.ReceiveRateLimit"/> behaves exactly as
/// before.
/// </summary>
/// <remarks>
/// <para>
/// A bucket starts full and refills at the configured rate, so a client may spend its whole burst at
/// once and normal traffic (a burst of gameplay messages, a large frame followed by quiet) is not a
/// false positive. Only traffic that keeps exceeding the sustained rate is refused.
/// </para>
/// <para>
/// The limit is per pipeline, i.e. per connection. The message-channel path (RUDP) and the framed
/// path (TCP, IPC) both apply it; stream frames (COM-F08) do not — their window already bounds them.
/// Bytes are measured after framing: a frame's payload length, excluding the 4-byte header. A
/// compressed frame is billed at its <b>decompressed</b> size (its wire size is charged before
/// decompression, the expansion after), and the decompression work itself is capped by the byte
/// budget still available — otherwise a stream of tiny high-ratio frames would spend CPU bounded only
/// by <see cref="MessageQueueOptions.MaxDecompressedFrameBytes"/> (COM-SEC-002). A frame that needs
/// more than the remaining budget is refused like any other over-limit message (drop, or disconnect
/// under <see cref="ReceiveLimitPolicy.Disconnect"/>).
/// </para>
/// </remarks>
public sealed class ReceiveRateLimitOptions
{
    private double _messagesPerSecond;
    private int _messageBurst;
    private long _bytesPerSecond;
    private long _byteBurst;
    private ReceiveLimitPolicy _policy = ReceiveLimitPolicy.Drop;

    /// <summary>
    /// Sustained inbound messages per second. <c>0</c> (default) disables the message dimension. The
    /// message is counted after a complete frame arrives, so one message always costs one token.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative, NaN, or infinite.</exception>
    public double MessagesPerSecond
    {
        get => _messagesPerSecond;
        set
        {
            if (value < 0 || double.IsNaN(value) || double.IsInfinity(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "The message rate must be a finite, non-negative number.");
            }

            _messagesPerSecond = value;
        }
    }

    /// <summary>
    /// How many messages may be spent at once. <c>0</c> (default) derives the burst from
    /// <see cref="MessagesPerSecond"/> — one second worth, at least one — so a configured rate also
    /// allows a same-size spike. Set it explicitly to tighten or widen that allowance.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int MessageBurst
    {
        get => _messageBurst;
        set
        {
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "The message burst must not be negative (0 = derive it from the rate).");
            }

            _messageBurst = value;
        }
    }

    /// <summary>
    /// Sustained inbound payload bytes per second. <c>0</c> (default) disables the byte dimension. A
    /// frame larger than the bucket's capacity is always refused while the byte limit is on — raise
    /// <see cref="ByteBurst"/> above the largest legitimate frame.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public long BytesPerSecond
    {
        get => _bytesPerSecond;
        set
        {
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "The byte rate must not be negative.");
            }

            _bytesPerSecond = value;
        }
    }

    /// <summary>
    /// How many payload bytes may be spent at once. <c>0</c> (default) derives the burst from
    /// <see cref="BytesPerSecond"/> — one second worth, at least one.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public long ByteBurst
    {
        get => _byteBurst;
        set
        {
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "The byte burst must not be negative (0 = derive it from the rate).");
            }

            _byteBurst = value;
        }
    }

    /// <summary>What happens when a message is over the limit. Default <see cref="ReceiveLimitPolicy.Drop"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined policy.</exception>
    public ReceiveLimitPolicy Policy
    {
        get => _policy;
        set
        {
            if (value != ReceiveLimitPolicy.Drop && value != ReceiveLimitPolicy.Disconnect)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown receive limit policy.");
            }

            _policy = value;
        }
    }
}
