using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Communication.Network.TCP;
using Communication.Shared.Channels;
using Communication.Shared.Connection;
using Communication.Shared.Messages;
using Communication.Shared.Sessions;
using Sandbox.Chat;

// 사용:
//   Chat.TCP server [port]          — 채팅 서버
//   Chat.TCP client [port] [이름]   — 채팅 클라이언트 (기본 32000 / guest)
//   Chat.TCP --selftest             — 프로세스 내 서버+클라이언트 자동 검증, 성공 시 exit 0
//   Chat.TCP --tls-selftest         — 같은 검증을 TLS로(자기서명 인증서 핀닝), 성공 시 exit 0

if (args.Length > 0 && args[0] == "--selftest")
{
    return await RunSelfTestAsync();
}

if (args.Length > 0 && args[0] == "--tls-selftest")
{
    return await RunTlsSelfTestAsync();
}

int port = args.Length > 1 && int.TryParse(args[1], out int parsed) ? parsed : 32000;
string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "client";

if (mode == "server")
{
    await RunServerAsync(port);
}
else
{
    string name = args.Length > 2 ? args[2] : "guest";
    await RunClientAsync(port, name);
}

return 0;

/// <summary>프로세스 내 루프백 서버+클라이언트로 왕복을 검증한다 — CI·스모크용.</summary>
static async Task<int> RunSelfTestAsync()
{
    const int roundTrips = 3;

    ConcurrentQueue<string> received = new();
    List<TcpSession> serverSessions = new();
    using TcpListener listener = new(System.Net.IPAddress.Loopback, 0);
    listener.Accepted += channel =>
    {
        TcpSession session = new(channel, new JsonChatConverter(), s => new SelfTestHandler(s, received));
        lock (serverSessions)
        {
            serverSessions.Add(session);
        }

        Console.WriteLine($"selftest: peer accepted ({listener.ActiveConnectionCount} active)");
    };
    listener.Start();
    int serverPort = ((System.Net.IPEndPoint)listener.LocalEndpoint!).Port;

    TcpConnector connector = new();
    if (!await connector.ConnectAsync("127.0.0.1", serverPort))
    {
        Console.Error.WriteLine("selftest: connect failed");
        return 1;
    }

    using TcpSession clientSession = new(connector.Channel!, new JsonChatConverter(), s => new SelfTestHandler(s, received));

    for (int i = 0; i < roundTrips; i++)
    {
        string text = $"roundtrip-{i}";
        await clientSession.SendAndFlushAsync(new ChatMessage { Sender = "selftest", Text = text });

        int expected = i + 1;
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (received.Count < expected && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        if (received.Count < expected)
        {
            Console.Error.WriteLine($"selftest: {text} not received");
            return 1;
        }

        Console.WriteLine($"selftest: round-trip {i + 1}/{roundTrips} OK");
    }

    clientSession.Disconnect();
    lock (serverSessions)
    {
        foreach (TcpSession session in serverSessions)
        {
            session.Dispose();
        }
    }

    Console.WriteLine($"selftest OK — {roundTrips}/{roundTrips} messages round-tripped");
    return 0;
}

/// <summary>같은 왕복을 TLS로 검증한다 — 자기서명 인증서를 지문으로 핀닝해 평문 대체가 끼어들 여지를 막는다.</summary>
static async Task<int> RunTlsSelfTestAsync()
{
    const int roundTrips = 3;

    using RSA key = RSA.Create(2048);
    CertificateRequest request = new("CN=ds-chat-tcp-selftest", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    using X509Certificate2 ephemeral = request.CreateSelfSigned(
        DateTimeOffset.UtcNow.AddMinutes(-1),
        DateTimeOffset.UtcNow.AddMinutes(10));

    // Round-trip through PKCS#12: SChannel (Windows) refuses an in-memory key for server auth
    // ("the platform does not support ephemeral keys"), the same re-import the TLS tests use.
    using X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12(
        ephemeral.Export(X509ContentType.Pfx),
        password: null,
        X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.Exportable);
    string expectedThumbprint = certificate.GetCertHashString();

    int validations = 0;
    ConcurrentQueue<string> received = new();
    List<TcpSession> serverSessions = new();
    using TcpListener listener = new(System.Net.IPAddress.Loopback, 0);
    listener.Accepted += channel =>
    {
        TcpSession session = new(channel, new JsonChatConverter(), s => new SelfTestHandler(s, received));
        lock (serverSessions)
        {
            serverSessions.Add(session);
        }

        Console.WriteLine($"tls-selftest: peer accepted ({listener.ActiveConnectionCount} active)");
    };
    listener.Start(new TcpTransportOptions { Tls = new TcpTlsOptions { ServerCertificate = certificate } });
    int serverPort = ((System.Net.IPEndPoint)listener.LocalEndpoint!).Port;

    TcpConnector connector = new();
    bool connected = await connector.ConnectAsync("127.0.0.1", serverPort, new TcpTransportOptions
    {
        Tls = new TcpTlsOptions
        {
            TargetHost = "127.0.0.1",
            RemoteCertificateValidation = (_, offered, _, _) =>
            {
                Interlocked.Increment(ref validations);
                return offered is not null
                    && offered.GetCertHashString().Equals(expectedThumbprint, StringComparison.OrdinalIgnoreCase);
            },
        },
    });
    if (!connected)
    {
        Console.Error.WriteLine("tls-selftest: connect failed");
        return 1;
    }

    if (Volatile.Read(ref validations) == 0)
    {
        Console.Error.WriteLine("tls-selftest: the connection was not validated — TLS was bypassed");
        return 1;
    }

    using TcpSession clientSession = new(connector.Channel!, new JsonChatConverter(), s => new SelfTestHandler(s, received));

    for (int i = 0; i < roundTrips; i++)
    {
        string text = $"tls-roundtrip-{i}";
        await clientSession.SendAndFlushAsync(new ChatMessage { Sender = "selftest", Text = text });

        int expected = i + 1;
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (received.Count < expected && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        if (received.Count < expected)
        {
            Console.Error.WriteLine($"tls-selftest: {text} not received");
            return 1;
        }

        Console.WriteLine($"tls-selftest: round-trip {i + 1}/{roundTrips} OK");
    }

    clientSession.Disconnect();
    lock (serverSessions)
    {
        foreach (TcpSession session in serverSessions)
        {
            session.Dispose();
        }
    }

    Console.WriteLine($"tls-selftest OK — {roundTrips}/{roundTrips} messages round-tripped over TLS ({validations} validation callbacks)");
    return 0;
}

static async Task RunServerAsync(int port){
    using TcpListener listener = new(System.Net.IPAddress.Any, port);

    listener.Accepted += channel =>
    {
        TcpSession session = new(channel, new JsonChatConverter(), s => new ChatHandler(s, isServer: true));
        ChatHandler.Join(session);
        session.Disconnected += (_, e) =>
        {
            ChatHandler.Leave(session);
            Console.WriteLine($"client left ({e.Reason}) — total {ChatHandler.RoomCount}");
        };

        Console.WriteLine($"client accepted — total {ChatHandler.RoomCount}");
    };

    listener.Start();
    Console.WriteLine($"server listening on {port} — Ctrl+C to stop");
    await Task.Delay(Timeout.Infinite);
}

static async Task RunClientAsync(int port, string name)
{
    TcpConnector connector = new();
    if (!await connector.ConnectAsync("127.0.0.1", port))
    {
        Console.WriteLine($"connect failed (127.0.0.1:{port})");
        return;
    }

    TcpSession session = new(connector.Channel!, new JsonChatConverter(), s => new ChatHandler(s, isServer: false));
    session.Disconnected += (_, e) => Console.WriteLine($"disconnected: {e.Reason}");
    Console.WriteLine($"connected as {name}. type messages, 'exit' to quit.");

    while (session.IsConnected())
    {
        string? line = Console.ReadLine();
        if (line is null || line == "exit")
        {
            break;
        }

        await session.SendAndFlushAsync(new ChatMessage { Sender = name, Text = line });
    }

    session.Disconnect();
}

/// <summary>샘플용 메시지. 직렬화 포맷은 앱 책임(라이브러리 범위 밖).</summary>
public sealed class ChatMessage
{
    public string Sender { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
}

/// <summary>샘플 로컬 직렬화기 — JSON. DS_MessageProtocol 주입 자리.</summary>
public sealed class JsonChatConverter : IMessageConverter
{
    public void Serialize(object message, IBufferWriter<byte> writer)
    {
        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(message, message.GetType());
        writer.Write(utf8);
    }

    public object Deserialize(ReadOnlySpan<byte> message)
        => JsonSerializer.Deserialize<ChatMessage>(message) ?? new ChatMessage();
}

/// <summary>서버는 수신 메시지를 다른 모두에게 방송하고, 클라이언트는 출력만 한다.</summary>
public sealed class ChatHandler : MessageHandler
{
    private static readonly ConcurrentDictionary<ISession, byte> Room = new();
    private readonly bool _isServer;

    public ChatHandler(ISession session, bool isServer)
        : base(session)
    {
        _isServer = isServer;
        Register<ChatMessage>(OnChat);
    }

    public static int RoomCount => Room.Count;

    public static void Join(ISession session) => Room[session] = 0;

    /// <summary>Per-recipient broadcast rate limit — one inbound message must not cost unbounded sends (amplification guard).</summary>
    public static BroadcastRateLimiter BroadcastLimit { get; set; } = new();

    public static long DroppedBroadcasts => BroadcastLimit.DroppedCount;

    public static void Leave(ISession session)
    {
        Room.TryRemove(session, out _);
        BroadcastLimit.Forget(session); // do not retain a bucket for a departed session
    }

    /// <summary>
    /// Broadcasts to every other connected peer within the per-recipient rate limit. Returns how many peers
    /// actually received it: a drop means the room is being pushed faster than that recipient may be sent to.
    /// </summary>
    public static int Broadcast(ChatMessage message, ISession? except)
    {
        int sent = 0;
        foreach (ISession peer in Room.Keys)
        {
            if (ReferenceEquals(peer, except) || !peer.IsConnected() || !BroadcastLimit.TryAcquire(peer))
            {
                continue;
            }

            _ = peer.SendAsync(message);
            sent++;
        }

        return sent;
    }

    private void OnChat(ChatMessage message)
    {
        Console.WriteLine($"[{message.Sender}] {message.Text}");

        if (_isServer)
        {
            Broadcast(message, Session); // 송신자에게는 에코하지 않는다.
        }
    }
}

/// <summary>selftest용 — 수신 텍스트를 큐에 기록만 한다.</summary>
public sealed class SelfTestHandler : MessageHandler
{
    private readonly ConcurrentQueue<string> _received;

    public SelfTestHandler(ISession session, ConcurrentQueue<string> received)
        : base(session)
    {
        _received = received;
        Register<ChatMessage>(OnChat);
    }

    private void OnChat(ChatMessage message) => _received.Enqueue(message.Text);
}
