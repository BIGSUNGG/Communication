using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Communication.Shared.Channels;
using Communication.Shared.Messages;
using Communication.Shared.Sessions;

namespace Communication.Tests;

/// <summary>
/// In-memory channel: reads return the fed bytes one byte at a time (validates partial reads);
/// writes only record.
/// </summary>
internal sealed class FakeByteChannel : IByteChannel
{
    private readonly ConcurrentQueue<byte> _readQueue = new();
    private readonly SemaphoreSlim _readAvailable = new(0);
    private readonly object _writeLock = new();
    private readonly List<byte[]> _writes = new();
    private readonly TaskCompletionSource<bool> _writeEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _blockedWriteEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource<bool>? _writeGate;
    private volatile bool _connected = true;
    private volatile bool _eof;

    public bool IsConnected => _connected;

    public IReadOnlyList<byte[]> Writes
    {
        get
        {
            lock (_writeLock)
            {
                return _writes.ToList();
            }
        }
    }

    public void SetConnected(bool value) => _connected = value;

    /// <summary>Signal completed when the first write enters the channel.</summary>
    public Task WriteEntered => _writeEntered.Task;

    /// <summary>Signal completed when a write reaches an active <see cref="BlockWrites"/> gate — i.e. the
    /// channel is provably holding somebody.</summary>
    public Task BlockedWriteEntered => _blockedWriteEntered.Task;

    /// <summary>Hook invoked right after a write is recorded (test use).</summary>
    public Action? OnWrite { get; set; }

    /// <summary>Supplies bytes to read. Feeds after EOF (<see cref="Complete"/>) are ignored —
    /// unlike a real stream (where bytes can arrive after FIN), no bytes can exist after the disconnect.</summary>
    public void Feed(ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
        {
            if (_eof)
            {
                return; // discard feeds after the EOF latch — matches real channel behavior.
            }

            _readQueue.Enqueue(b);
            _readAvailable.Release();
        }
    }

    /// <summary>Signals end of stream (remote close) and latches it. Releases waiting reads via the semaphore so they return 0.</summary>
    public void Complete()
    {
        _eof = true;
        _readAvailable.Release(1024);
    }

    /// <summary>Blocks subsequent writes until the gate is released.</summary>
    public void BlockWrites()
    {
        lock (_writeLock)
        {
            _writeGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public void ReleaseWrites()
    {
        TaskCompletionSource<bool>? gate;
        lock (_writeLock)
        {
            gate = _writeGate;
            _writeGate = null;
        }

        gate?.TrySetResult(true);
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        // If the latched EOF was already drained, return it again immediately (matches a real stream's repeated 0 returns).
        if (_eof && _readQueue.IsEmpty)
        {
            return 0;
        }

        await _readAvailable.WaitAsync(cancellationToken).ConfigureAwait(false);

        if (_readQueue.TryDequeue(out byte value))
        {
            buffer.Span[0] = value;
            return 1;
        }

        return 0; // released by Complete() — end of stream
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        _writeEntered.TrySetResult(true);

        TaskCompletionSource<bool>? gate;
        lock (_writeLock)
        {
            gate = _writeGate;
        }

        if (gate != null)
        {
            _blockedWriteEntered.TrySetResult(true);
            await gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        lock (_writeLock)
        {
            _writes.Add(buffer.ToArray());
        }

        OnWrite?.Invoke();
    }

    public void Dispose() => _connected = false;
}

/// <summary>String ↔ UTF8 converter.</summary>
internal sealed class StringConverter : IMessageConverter
{
    public void Serialize(object message, IBufferWriter<byte> writer)
    {
        byte[] bytes = Encoding.UTF8.GetBytes((string)message);
        writer.Write(bytes);
    }

    public object Deserialize(ReadOnlySpan<byte> message) => Encoding.UTF8.GetString(message);
}

/// <summary>Converter that throws only on a designated message (validates the isolation path).</summary>
internal sealed class SelectiveThrowingConverter : IMessageConverter
{
    private readonly string _throwOn;

    public SelectiveThrowingConverter(string throwOn) => _throwOn = throwOn;

    public void Serialize(object message, IBufferWriter<byte> writer)
    {
        if (message is string text && text == _throwOn)
        {
            throw new InvalidOperationException("serialize exploded");
        }

        writer.Write(Encoding.UTF8.GetBytes((string)message));
    }

    public object Deserialize(ReadOnlySpan<byte> message) => Encoding.UTF8.GetString(message);
}

/// <summary>Converter that throws only on a designated body (validates the receive-disconnect path).</summary>
internal sealed class SelectiveThrowingDeserializer : IMessageConverter
{
    private readonly string _throwOn;

    public SelectiveThrowingDeserializer(string throwOn) => _throwOn = throwOn;

    public void Serialize(object message, IBufferWriter<byte> writer)
        => writer.Write(Encoding.UTF8.GetBytes((string)message));

    public object Deserialize(ReadOnlySpan<byte> message)
    {
        string text = Encoding.UTF8.GetString(message);
        if (text == _throwOn)
        {
            throw new InvalidOperationException("deserialize exploded");
        }

        return text;
    }
}

/// <summary>Converter that writes nothing (validates empty-payload rejection).</summary>
internal sealed class EmptyConverter : IMessageConverter
{
    public void Serialize(object message, IBufferWriter<byte> writer)
    {
    }

    public object Deserialize(ReadOnlySpan<byte> message) => Encoding.UTF8.GetString(message);
}

/// <summary>Derived options for verifying send-option delivery.</summary>
internal sealed class TestSendOptions : SendOptions
{
}

/// <summary>
/// Fake message-oriented channel. Records sent payloads/options; receives are raised from tests.
/// </summary>
internal sealed class FakeMessageChannel : IMessageChannel
{
    private readonly object _lock = new();
    private readonly List<(byte[] Payload, SendOptions? Options)> _sent = new();
    private readonly TaskCompletionSource<bool> _sendEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource<bool>? _sendGate;
    private volatile bool _connected = true;
    private volatile Exception? _sendFailure;

    public bool IsConnected => _connected;

    public event Action<ReadOnlyMemory<byte>>? MessageReceived;

    /// <summary>Recorded sends (payload copies, options).</summary>
    public IReadOnlyList<(byte[] Payload, SendOptions? Options)> Sent
    {
        get
        {
            lock (_lock)
            {
                return _sent.ToList();
            }
        }
    }

    public void SetConnected(bool value) => _connected = value;

    /// <summary>Fails subsequent sends with the given exception.</summary>
    public void FailSend(Exception failure) => _sendFailure = failure;

    /// <summary>Clears a failure installed by <see cref="FailSend"/>.</summary>
    public void ClearSendFailure() => _sendFailure = null;

    /// <summary>Completes when the first send enters the channel (before any blocking gate).</summary>
    public Task SendEntered => _sendEntered.Task;

    /// <summary>Blocks subsequent sends until <see cref="ReleaseSends"/>; the gate honors the send cancellation token, like a real channel.</summary>
    public void BlockSends()
    {
        lock (_lock)
        {
            _sendGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public void ReleaseSends()
    {
        TaskCompletionSource<bool>? gate;
        lock (_lock)
        {
            gate = _sendGate;
            _sendGate = null;
        }

        gate?.TrySetResult(true);
    }

    /// <summary>Raises <see cref="MessageReceived"/> as if from the remote.</summary>
    public void RaiseReceived(ReadOnlyMemory<byte> payload) => MessageReceived?.Invoke(payload);

    /// <summary>Hook invoked right after a send is recorded (test use).</summary>
    public Action? OnSend { get; set; }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> payload, SendOptions? options = null, CancellationToken cancellationToken = default)
    {
        _sendEntered.TrySetResult(true);

        TaskCompletionSource<bool>? gate;
        lock (_lock)
        {
            gate = _sendGate;
        }

        if (gate != null)
        {
            await gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        Exception? failure = _sendFailure;
        if (failure != null)
        {
            throw failure;
        }

        lock (_lock)
        {
            _sent.Add((payload.ToArray(), options));
        }

        OnSend?.Invoke();
    }

    public void Dispose() => _connected = false;
}

/// <summary>Handler that records received messages. Throws on a designated message.</summary>
internal sealed class RecordingHandler : IMessageHandler
{
    private readonly string? _throwOn;
    private readonly List<object> _messages = new();
    private readonly object _lock = new();

    public RecordingHandler(string? throwOn = null) => _throwOn = throwOn;

    public IReadOnlyList<object> Messages
    {
        get
        {
            lock (_lock)
            {
                return _messages.ToList();
            }
        }
    }

    public void HandleMessage(object message)
    {
        lock (_lock)
        {
            _messages.Add(message);
        }

        if (message is string text && text == _throwOn)
        {
            throw new InvalidOperationException("handler exploded");
        }
    }
}

/// <summary>Minimal session for tests.</summary>
internal sealed class TestSession : Session
{
    public TestSession(IByteChannel channel, IMessageConverter converter, IMessageHandler handler, MessageQueueOptions? options = null, string? transport = null)
        : base(channel)
    {
        AttachPipeline(new MessagePipeline(channel, converter, handler, options) { Transport = transport });
    }
}

/// <summary>A session with no pipeline attached (validates the unattached-send contract).</summary>
internal sealed class UnattachedTestSession : Session
{
    public UnattachedTestSession(IByteChannel channel)
        : base(channel)
    {
    }
}

/// <summary>Trace listener that captures output (validates startup warnings) — must be removed after use (global state).</summary>
internal sealed class TraceCapture : TraceListener
{
    private readonly List<string> _messages = new();

    public IReadOnlyList<string> Messages
    {
        get
        {
            lock (_messages)
            {
                return _messages.ToList();
            }
        }
    }

    public override void Write(string? message) => Add(message);

    public override void WriteLine(string? message) => Add(message);

    private void Add(string? message)
    {
        if (message is null)
        {
            return;
        }

        lock (_messages)
        {
            _messages.Add(message);
        }
    }
}

/// <summary>Handler that blocks inside <see cref="HandleMessage"/> until released — used to prove teardown does not wait for it.</summary>
internal sealed class SlowHandler : IMessageHandler
{
    private readonly System.Threading.ManualResetEventSlim _release = new(false);
    private int _entered;

    public int Entered => Volatile.Read(ref _entered);

    public void Release() => _release.Set();

    public void HandleMessage(object message)
    {
        Interlocked.Increment(ref _entered);
        _release.Wait(TimeSpan.FromSeconds(10));
    }
}
