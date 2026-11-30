using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Communication.Shared.Observability;

/// <summary>
/// The library's single observability surface: one <see cref="System.Diagnostics.Metrics.Meter"/>
/// named <c>Communication</c> and one <see cref="System.Diagnostics.ActivitySource"/> with the same
/// name, shared by every transport in the family (TCP, RUDP, IPC).
/// </summary>
/// <remarks>
/// <para>
/// Nothing is measured unless the process subscribes: every recorder checks
/// <c>Instrument.Enabled</c> first, so an application without a listener pays a boolean test per
/// call and never builds tags. Subscribe once at startup:
/// </para>
/// <code>
/// using MeterProvider provider = Sdk.CreateMeterProviderBuilder()
///     .AddMeter(CommunicationMetrics.Name)
///     .AddConsoleExporter()
///     .Build();
/// </code>
/// <para>
/// <see cref="Instrument"/> names are a compatibility contract — dashboards and tests match on the
/// exact strings. Tags are lowercase: <c>transport</c> (<c>tcp</c>/<c>rudp</c>/<c>ipc</c>),
/// <c>session_id</c> (per-session instruments only, so cardinality follows the live session count),
/// <c>reason</c> (why something was refused or dropped), <c>direction</c> (<c>send</c>/<c>receive</c>).
/// </para>
/// </remarks>
public static class CommunicationMetrics
{
    /// <summary>Meter and ActivitySource name every instrument in this library belongs to.</summary>
    public const string Name = "Communication";

    /// <summary>Tag key: transport stack — <c>tcp</c>, <c>rudp</c>, or <c>ipc</c>.</summary>
    public const string TransportTag = "transport";

    /// <summary>Tag key: session identifier. Attached only to per-session instruments.</summary>
    public const string SessionIdTag = "session_id";

    /// <summary>Tag key: why a connect attempt, handshake or message was refused or dropped.</summary>
    public const string ReasonTag = "reason";

    /// <summary>Tag key: queue direction — <c>send</c> or <c>receive</c>.</summary>
    public const string DirectionTag = "direction";

    /// <summary>Tag key: what the pipeline did in response — <c>drop</c> or <c>disconnect</c>.</summary>
    public const string ActionTag = "action";

    public const string TransportTcp = "tcp";
    public const string TransportRudp = "rudp";
    public const string TransportIpc = "ipc";

    /// <summary>Value of the <c>direction</c> tag for outbound queues.</summary>
    public const string SendDirection = "send";

    /// <summary>Value of the <c>direction</c> tag for inbound (dispatch) queues.</summary>
    public const string ReceiveDirection = "receive";

    /// <summary>The shared ActivitySource — handshake spans. Inactive (zero cost) until a listener samples.</summary>
    public static ActivitySource ActivitySource { get; } = new(Name);

    private static readonly Meter Source = new(Name);

    private static readonly Counter<long> MessagesSent = Source.CreateCounter<long>(
        "communication.messages.sent", "{message}", "Messages handed to the transport.");

    private static readonly Counter<long> MessagesReceived = Source.CreateCounter<long>(
        "communication.messages.received", "{message}", "Messages deserialized and dispatched to the handler.");

    private static readonly Counter<long> MessagesSendFailed = Source.CreateCounter<long>(
        "communication.messages.send_failed", "{message}", "Messages isolated instead of sent (serialization, validation or transport refusal).");

    private static readonly Counter<long> MessagesDropped = Source.CreateCounter<long>(
        "communication.messages.dropped", "{message}", "Messages dropped before dispatch, or refused by the send budget — tagged by reason.");

    private static readonly Counter<long> RateLimitRejected = Source.CreateCounter<long>(
        "communication.rate_limit.rejected", "{message}", "Received messages refused by the inbound rate limit — tagged by reason (messages or bytes) and action (drop or disconnect).");

    private static readonly Counter<long> PayloadBytesSent = Source.CreateCounter<long>(
        "communication.payload.bytes_sent", "By", "Serialized payload bytes handed to the transport.");

    private static readonly Counter<long> PayloadBytesReceived = Source.CreateCounter<long>(
        "communication.payload.bytes_received", "By", "Received payload bytes before deserialization.");

    private static readonly Counter<long> PayloadsCompressed = Source.CreateCounter<long>(
        "communication.compression.sent", "{message}", "Payloads sent Brotli-compressed (compression on and the result was smaller).");

    private static readonly Counter<long> PayloadsDecompressed = Source.CreateCounter<long>(
        "communication.compression.received", "{message}", "Compressed payloads decompressed before deserialization.");

    private static readonly Counter<long> PayloadBytesSaved = Source.CreateCounter<long>(
        "communication.compression.bytes_saved", "By", "Wire bytes avoided by compressing instead of sending the raw payload.");

    private static readonly Counter<long> ConnectAttempts = Source.CreateCounter<long>(
        "communication.connect.attempts", "{attempt}", "Outbound connect attempts (one per connector call).");

    private static readonly Counter<long> ConnectRejected = Source.CreateCounter<long>(
        "communication.connect.rejected", "{connection}", "Inbound connections refused by a listener — tagged by reason.");

    private static readonly Counter<long> ReconnectBlocked = Source.CreateCounter<long>(
        "communication.reconnect.blocked", "{attempt}", "Reconnect attempts held back by an open circuit breaker (cooldown waits).");

    private static readonly Counter<long> CircuitOpened = Source.CreateCounter<long>(
        "communication.reconnect.circuit_opened", "{event}", "Times a reconnect circuit breaker opened after consecutive failures.");

    private static readonly Counter<long> HandshakesFailed = Source.CreateCounter<long>(
        "communication.handshakes.failed", "{handshake}", "TLS/DTLS handshakes that did not complete — tagged by reason.");

    private static readonly UpDownCounter<long> SessionsActive = Source.CreateUpDownCounter<long>(
        "communication.sessions.active", "{session}", "Sessions with an attached, started pipeline.");

    private static readonly UpDownCounter<long> QueuePendingMessages = Source.CreateUpDownCounter<long>(
        "communication.queue.pending_messages", "{message}", "Messages queued and not yet sent or dispatched — tagged by direction.");

    private static readonly UpDownCounter<long> QueuePendingBytes = Source.CreateUpDownCounter<long>(
        "communication.queue.pending_bytes", "By", "Serialized bytes queued and not yet sent, or received and not yet dispatched — tagged by direction.");

    private static readonly Histogram<double> HandshakeDuration = Source.CreateHistogram<double>(
        "communication.handshake.duration", "ms", "TLS/DTLS handshake duration (successful and failed handshakes).");

    private static readonly Histogram<double> SendDuration = Source.CreateHistogram<double>(
        "communication.send.duration", "ms", "Time one send occupied the transport (one coalesced batch or one message).");

    /// <summary>Whether the send-duration histogram has a listener — call before taking a timestamp.</summary>
    public static bool SendTimingEnabled => SendDuration.Enabled;

    /// <summary>Whether the handshake-duration histogram has a listener — call before taking a timestamp.</summary>
    public static bool HandshakeTimingEnabled => HandshakeDuration.Enabled;

    /// <summary>Elapsed milliseconds since <paramref name="startTimestamp"/> (a <see cref="Stopwatch.GetTimestamp"/> value).</summary>
    public static double ElapsedMilliseconds(long startTimestamp)
        => (Stopwatch.GetTimestamp() - startTimestamp) * 1000.0 / Stopwatch.Frequency;

    /// <summary>Records messages (and the serialized bytes they carried) handed to the transport.</summary>
    public static void RecordSent(long messages, long bytes, string? transport, string? sessionId)
    {
        if (messages > 0 && MessagesSent.Enabled)
        {
            MessagesSent.Add(messages, SessionTags(transport, sessionId));
        }

        if (bytes > 0 && PayloadBytesSent.Enabled)
        {
            PayloadBytesSent.Add(bytes, SessionTags(transport, sessionId));
        }
    }

    /// <summary>Records one message deserialized and dispatched to the handler.</summary>
    public static void RecordReceived(long bytes, string? transport, string? sessionId)
    {
        if (MessagesReceived.Enabled)
        {
            MessagesReceived.Add(1, SessionTags(transport, sessionId));
        }

        if (bytes > 0 && PayloadBytesReceived.Enabled)
        {
            PayloadBytesReceived.Add(bytes, SessionTags(transport, sessionId));
        }
    }

    /// <summary>Records one message isolated instead of sent (the session stays connected).</summary>
    public static void RecordSendFailed(string? transport, string? sessionId)
    {
        if (MessagesSendFailed.Enabled)
        {
            MessagesSendFailed.Add(1, SessionTags(transport, sessionId));
        }
    }

    /// <summary>Records one payload sent compressed, and the raw bytes the compression avoided.</summary>
    public static void RecordCompressed(long rawBytes, long compressedBytes, string? transport, string? sessionId)
    {
        if (PayloadsCompressed.Enabled)
        {
            PayloadsCompressed.Add(1, SessionTags(transport, sessionId));
        }

        if (rawBytes > compressedBytes && PayloadBytesSaved.Enabled)
        {
            PayloadBytesSaved.Add(rawBytes - compressedBytes, SessionTags(transport, sessionId));
        }
    }

    /// <summary>Records one payload decompressed before deserialization.</summary>
    public static void RecordDecompressed(string? transport, string? sessionId)
    {
        if (PayloadsDecompressed.Enabled)
        {
            PayloadsDecompressed.Add(1, SessionTags(transport, sessionId));
        }
    }

    /// <summary>Records one message that never reached the wire or the handler, with the reason.</summary>
    public static void RecordDropped(string reason, string? transport, string? sessionId)
    {
        if (!MessagesDropped.Enabled)
        {
            return;
        }

        TagList tags = SessionTags(transport, sessionId);
        tags.Add(ReasonTag, reason);
        MessagesDropped.Add(1, tags);
    }

    /// <summary>Records one message refused by the inbound rate limit, and the response taken.</summary>
    /// <param name="reason"><c>messages</c> or <c>bytes</c>.</param>
    /// <param name="action"><c>drop</c> or <c>disconnect</c>.</param>
    /// <param name="transport">Transport stack (<c>tcp</c>, <c>rudp</c>, <c>ipc</c>).</param>
    /// <param name="sessionId">Session identifier; may be <c>null</c> if the owner did not publish one.</param>
    public static void RecordRateLimitRejected(string reason, string action, string? transport, string? sessionId)
    {
        if (!RateLimitRejected.Enabled)
        {
            return;
        }

        TagList tags = SessionTags(transport, sessionId);
        tags.Add(ReasonTag, reason);
        tags.Add(ActionTag, action);
        RateLimitRejected.Add(1, tags);
    }

    /// <summary>Records one outbound connect attempt.</summary>
    public static void RecordConnectAttempt(string transport)
    {
        if (ConnectAttempts.Enabled)
        {
            ConnectAttempts.Add(1, TransportTags(transport));
        }
    }

    /// <summary>Records one inbound connection refused by a listener.</summary>
    public static void RecordConnectRejected(string reason, string transport)
    {
        if (!ConnectRejected.Enabled)
        {
            return;
        }

        TagList tags = TransportTags(transport);
        tags.Add(ReasonTag, reason);
        ConnectRejected.Add(1, tags);
    }

    /// <summary>Records one reconnect attempt held back while the circuit breaker was open.</summary>
    public static void RecordReconnectBlocked(string? transport)
    {
        if (ReconnectBlocked.Enabled)
        {
            ReconnectBlocked.Add(1, TransportTags(transport));
        }
    }

    /// <summary>Records a circuit breaker opening (or re-opening) after consecutive failed attempts.</summary>
    public static void RecordCircuitOpened(string? transport)
    {
        if (CircuitOpened.Enabled)
        {
            CircuitOpened.Add(1, TransportTags(transport));
        }
    }

    /// <summary>Records one failed TLS/DTLS handshake.</summary>
    public static void RecordHandshakeFailed(string reason, string transport)
    {
        if (!HandshakesFailed.Enabled)
        {
            return;
        }

        TagList tags = TransportTags(transport);
        tags.Add(ReasonTag, reason);
        HandshakesFailed.Add(1, tags);
    }

    /// <summary>Records a successful handshake's duration.</summary>
    public static void RecordHandshakeDuration(double milliseconds, string transport)
    {
        if (HandshakeDuration.Enabled)
        {
            HandshakeDuration.Record(milliseconds, TransportTags(transport));
        }
    }

    /// <summary>Records how long one send occupied the transport.</summary>
    public static void RecordSendDuration(double milliseconds, string? transport, string? sessionId)
    {
        if (SendDuration.Enabled)
        {
            SendDuration.Record(milliseconds, SessionTags(transport, sessionId));
        }
    }

    /// <summary>Records a session whose pipeline was attached and started.</summary>
    public static void SessionOpened(string? transport)
    {
        if (SessionsActive.Enabled)
        {
            SessionsActive.Add(1, TransportTags(transport));
        }
    }

    /// <summary>Records a session that disconnected (exactly once per opened session).</summary>
    public static void SessionClosed(string? transport)
    {
        if (SessionsActive.Enabled)
        {
            SessionsActive.Add(-1, TransportTags(transport));
        }
    }

    /// <summary>Moves the pending-send-message gauge.</summary>
    public static void RecordQueueMessages(long delta, string direction, string? transport, string? sessionId)
    {
        if (delta == 0 || !QueuePendingMessages.Enabled)
        {
            return;
        }

        TagList tags = SessionTags(transport, sessionId);
        tags.Add(DirectionTag, direction);
        QueuePendingMessages.Add(delta, tags);
    }

    /// <summary>Moves the pending-bytes gauge.</summary>
    public static void RecordQueueBytes(long delta, string direction, string? transport, string? sessionId)
    {
        if (delta == 0 || !QueuePendingBytes.Enabled)
        {
            return;
        }

        TagList tags = SessionTags(transport, sessionId);
        tags.Add(DirectionTag, direction);
        QueuePendingBytes.Add(delta, tags);
    }

    private static TagList TransportTags(string? transport)
    {
        TagList tags = default;
        if (transport is not null)
        {
            tags.Add(TransportTag, transport);
        }

        return tags;
    }

    private static TagList SessionTags(string? transport, string? sessionId)
    {
        TagList tags = default;
        if (transport is not null)
        {
            tags.Add(TransportTag, transport);
        }

        if (sessionId is not null)
        {
            tags.Add(SessionIdTag, sessionId);
        }

        return tags;
    }
}
