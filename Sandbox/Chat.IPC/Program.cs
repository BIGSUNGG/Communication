using System.Buffers;
using System.Collections.Concurrent;
using System.Text.Json;
using Communication.IPC.Stream;
using Communication.Shared.Channels;
using Communication.Shared.Connection;
using Communication.Shared.Messages;
using Communication.Shared.Sessions;
using Sandbox.Chat;

// 사용:
//   Chat.IPC server [파이프명]          — 채팅 서버 (기본 ds-chat-ipc)
//   Chat.IPC client [파이프명] [이름]   — 채팅 클라이언트 (기본 ds-chat-ipc / guest)
//   Chat.IPC --selftest                 — 프로세스 내 서버+클라이언트 자동 검증, 성공 시 exit 0
//   Chat.IPC --uds-selftest             — 같은 검증을 Unix 도메인 소켓으로, 성공 시 exit 0

if (args.Length > 0 && args[0] == "--selftest")
{
    return await RunSelfTestAsync();
}

if (args.Length > 0 && args[0] == "--uds-selftest")
{
    return await RunUdsSelfTestAsync();
}

string pipeName = args.Length > 1 ? args[1] : "ds-chat-ipc";
string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "client";

if (mode == "server")
{
    await RunServerAsync(pipeName);
}
else
{
    string name = args.Length > 2 ? args[2] : "guest";
    await RunClientAsync(pipeName, name);
}

return 0;

/// <summary>프로세스 내 루프백 서버+클라이언트로 왕복을 검증한다 — CI·스모크용.</summary>
static async Task<int> RunSelfTestAsync()
{
    const int roundTrips = 3;
    string pipeName = $"ds-chat-ipc-selftest-{Guid.NewGuid():N}";

    ConcurrentQueue<string> received = new();
    List<IpcSession> serverSessions = new();
    using IpcListener listener = new(pipeName);
    listener.Accepted += channel =>
    {
        IpcSession session = new(channel, new JsonChatConverter(), s => new SelfTestHandler(s, received));
        lock (serverSessions)
        {
            serverSessions.Add(session);
        }

        Console.WriteLine($"selftest: peer accepted ({listener.ActiveConnectionCount} active)");
    };
    listener.Start();

    IpcConnector connector = new();
    if (!await connector.ConnectAsync(pipeName, new IpcTransportOptions { ConnectTimeout = 5000 }))
    {
        Console.Error.WriteLine("selftest: connect failed");
        return 1;
    }

    using IpcSession clientSession = new(connector.Channel!, new JsonChatConverter(), s => new SelfTestHandler(s, received));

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
        foreach (IpcSession session in serverSessions)
        {
            session.Dispose();
        }
    }

    Console.WriteLine($"selftest OK — {roundTrips}/{roundTrips} messages round-tripped over pipe '{pipeName}'");
    return 0;
}

/// <summary>Same round trip as <c>--selftest</c>, over a Unix domain socket (Windows 10+/Linux/macOS).</summary>
static async Task<int> RunUdsSelfTestAsync()
{
    const int roundTrips = 3;
    // Short name: AF_UNIX sun_path is 108 bytes and the temp directory is already long.
    string socketPath = Path.Combine(
        Path.GetTempPath(),
        "ds-chat-uds-" + Guid.NewGuid().ToString("N").Substring(0, 12) + ".sock");

    ConcurrentQueue<string> received = new();
    List<IpcSession> serverSessions = new();
    using UdsListener listener = new(socketPath, new UdsListenerOptions { AllowAnyLocalUser = true });
    listener.Accepted += channel =>
    {
        IpcSession session = new(channel, new JsonChatConverter(), s => new SelfTestHandler(s, received));
        lock (serverSessions)
        {
            serverSessions.Add(session);
        }
    };
    listener.Start();

    UdsConnector connector = new();
    if (!await connector.ConnectAsync(socketPath, new IpcTransportOptions { ConnectTimeout = 5000 }))
    {
        Console.Error.WriteLine("uds-selftest: connect failed");
        return 1;
    }

    using IpcSession clientSession = new(connector.Channel!, new JsonChatConverter(), s => new SelfTestHandler(s, received));

    for (int i = 0; i < roundTrips; i++)
    {
        string text = $"uds-roundtrip-{i}";
        await clientSession.SendAndFlushAsync(new ChatMessage { Sender = "selftest", Text = text });

        int expected = i + 1;
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (received.Count < expected && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        if (received.Count < expected)
        {
            Console.Error.WriteLine($"uds-selftest: {text} not received");
            return 1;
        }

        Console.WriteLine($"uds-selftest: round-trip {i + 1}/{roundTrips} OK");
    }

    clientSession.Disconnect();
    lock (serverSessions)
    {
        foreach (IpcSession session in serverSessions)
        {
            session.Dispose();
        }
    }

    Console.WriteLine($"uds-selftest OK — {roundTrips}/{roundTrips} messages round-tripped over '{socketPath}'");
    return 0;
}

static async Task RunServerAsync(string pipeName){
    using IpcListener listener = new(pipeName);

    listener.Accepted += channel =>
    {
        IpcSession session = new(channel, new JsonChatConverter(), s => new ChatHandler(s, isServer: true));
        ChatHandler.Join(session);
        session.Disconnected += (_, e) =>
        {
            ChatHandler.Leave(session);
            Console.WriteLine($"client left ({e.Reason}) — total {ChatHandler.RoomCount}");
        };

        Console.WriteLine($"client accepted — total {ChatHandler.RoomCount}");
    };

    listener.Start();
    Console.WriteLine($"server listening on pipe '{pipeName}' — Ctrl+C to stop");
    await Task.Delay(Timeout.Infinite);
}

static async Task RunClientAsync(string pipeName, string name)
{
    IpcConnector connector = new();
    if (!await connector.ConnectAsync(pipeName, new IpcTransportOptions { ConnectTimeout = 5000 }))
    {
        Console.WriteLine($"connect failed (pipe '{pipeName}')");
        return;
    }

    IpcSession session = new(connector.Channel!, new JsonChatConverter(), s => new ChatHandler(s, isServer: false));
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
