using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Org.BouncyCastle.Tls;
using SharedDisconnectReason = Communication.Shared.Connection.DisconnectReason;

namespace Communication.Network.RUDP;

/// <summary>
/// Adapter that puts BouncyCastle's DTLS <c>DatagramTransport</c> on top of the RUDP channel.
/// Feeds the channel's push-based <c>MessageReceived</c> into a queue that serves BC's
/// pull-based <c>Receive</c>, and drains BC-encoded records into channel sends
/// (ReliableOrdered by default).
/// </summary>
/// <remarks>
/// The handshake (synchronous thread) and the data phase (the wrapped channel's pump) share
/// the same queue — at any moment there is exactly one receive consumer. One record becomes
/// one wire message (large records are fragmented/reassembled by LiteNetLib's reliable channel).
/// </remarks>
internal class RudpDtlsTransport : DatagramTransport, IDisposable
{
    private const int DatagramLimit = 65_507; // max UDP datagram — record size cap

    private readonly RudpMessageChannel _channel;
    private readonly ConcurrentQueue<byte[]> _inbound = new();
    private readonly SemaphoreSlim _available = new(0);
    private volatile bool _closed;

    /// <summary>
    /// Delivery method to apply to the next sent record. The wrapped channel sets it right
    /// before <c>DtlsTransport.Send</c> and clears it under the same lock — relies on the send
    /// call chain being synchronous (handshake sends are always ReliableOrdered).
    /// </summary>
    private RudpDeliveryMethod? _nextDelivery;

    internal RudpDtlsTransport(RudpMessageChannel channel)
    {
        _channel = channel;
        _channel.MessageReceived += OnRecordReceived;
        _channel.TransportDisconnected += OnTransportDisconnected;
    }

    public int GetReceiveLimit() => DatagramLimit;

    public int GetSendLimit() => DatagramLimit;

    /// <summary>Takes a received record. Returns 0 after the wait elapses with no data (BC's retransmit logic handles it); throws if closed.</summary>
    public int Receive(byte[] buf, int off, int len, int waitMillis)
        => Receive(buf.AsSpan(off, len), waitMillis);

    /// <summary>
    /// Span overload — the real implementation. Receive consumers (the handshake thread and
    /// the data pump) come through this path. <b>virtual is required</b>: the BC netstandard2.0
    /// build has no Span overload, so at compile time this does not bind as an interface
    /// implementation — when a .NET 6+ host loads the net6.0 BC build (with extra Span abstract
    /// members), a non-virtual method cannot be bound to the interface slot and
    /// TypeLoadException follows. Publishing it virtual satisfies both builds.
    /// </summary>
    public virtual int Receive(Span<byte> buffer, int waitMillis)
    {
        while (true)
        {
            if (_inbound.TryDequeue(out byte[]? record))
            {
                int n = Math.Min(buffer.Length, record.Length);
                record.AsSpan(0, n).CopyTo(buffer);
                return n;
            }

            if (_closed)
            {
                throw new IOException("The RUDP DTLS transport is closed.");
            }

            if (waitMillis == 0 || !_available.Wait(waitMillis))
            {
                return 0;
            }
        }
    }

    /// <summary>Sends one BC-encoded record through the channel. Throws if closed.</summary>
    public void Send(byte[] buf, int off, int len)
    {
        if (_closed)
        {
            throw new IOException("The RUDP DTLS transport is closed.");
        }

        // Path called by BC (netstandard build) — hands BC's internally reused buffer to the
        // channel as a Memory without copying. The channel (LiteNetLib) send completes
        // synchronously by copying, so by the time GetResult() returns the data has already
        // moved into the LiteNetLib packet (buffer lifetime satisfied). Removes the old
        // implementation's record.ToArray() double copy.
        _channel.SendAsync(buf.AsMemory(off, len), new RudpSendOptions(_nextDelivery ?? RudpDeliveryMethod.ReliableOrdered))
            .GetAwaiter()
            .GetResult();
    }

    /// <summary>
    /// Span overload — the path called by the net6.0 BC build. A Span has no owner, so copy
    /// into a pooled rental (zero allocations). Published virtual for the same reason as
    /// <see cref="Receive(Span{byte},int)"/> (BC dual-build compatibility).
    /// </summary>
    public virtual void Send(ReadOnlySpan<byte> record)
    {
        if (_closed)
        {
            throw new IOException("The RUDP DTLS transport is closed.");
        }

        byte[] packet = ArrayPool<byte>.Shared.Rent(record.Length);
        try
        {
            record.CopyTo(packet);
            _channel.SendAsync(packet.AsMemory(0, record.Length), new RudpSendOptions(_nextDelivery ?? RudpDeliveryMethod.ReliableOrdered))
                .GetAwaiter()
                .GetResult();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(packet);
        }
    }

    /// <summary>Closes the transport. In-flight <c>Receive</c> waits release immediately as failed (the handshake-timeout abort path).</summary>
    public void Close()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        _available.Release(); // lets a waiter observe _closed
    }

    /// <summary>
    /// Closes the transport and disposes the wait semaphore. Deterministic cleanup of the only
    /// resource that can outlive a close (the semaphore) — after disposal, new waits
    /// (<see cref="WaitDataAsync"/> and the synchronous <c>Wait</c>) unwind with an exception;
    /// remaining waiters are already on a teardown path (pump exit, aborted handshake), so that
    /// exception serves as the intended termination signal. Double disposal and calls after
    /// Close are both harmless.
    /// </summary>
    public void Dispose()
    {
        Close();
        _available.Dispose();
    }

    /// <summary>Waits asynchronously for the next record arrival — wakes on both arrival and close.</summary>
    internal Task WaitDataAsync() => _available.WaitAsync();

    /// <summary>
    /// Whether unconsumed raw records remain queued — the guard that keeps the pump from
    /// calling <c>DtlsTransport.Receive</c> on an empty queue. BC's Span-based receive can
    /// block (even at 0ms wait) until a complete record arrives, so an empty-queue call would
    /// hold the pump lock forever (= send deadlock).
    /// </summary>
    internal bool HasPendingData => !_inbound.IsEmpty;

    /// <summary>Called by the wrapped channel's send under its lock — sets the delivery method applied to the next record.</summary>
    internal void SetNextDelivery(RudpDeliveryMethod? method) => _nextDelivery = method;

    private void OnRecordReceived(ReadOnlyMemory<byte> record)
    {
        if (_closed)
        {
            return; // late record after close — drop it without signaling the disposed semaphore
        }

        // The payload is valid only inside the callback (IMessageChannel contract) — copy to take ownership.
        _inbound.Enqueue(record.ToArray());
        try
        {
            _available.Release();
        }
        catch (ObjectDisposedException)
        {
            // Disposal race window (Dispose between the closed check and Release) — quietly dropped with the late record.
        }
    }

    private void OnTransportDisconnected(SharedDisconnectReason _) => Close();
}
