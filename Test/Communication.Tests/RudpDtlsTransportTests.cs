using System.Buffers;
using Communication.Network.RUDP;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// Unit coverage for the DTLS inbound queue's pooled-buffer contract. No sockets and no receive
/// pump, so this class runs in parallel with the network tests (COM-PERF-002).
/// </summary>
public class RudpDtlsTransportTests
{
    /// <summary>Pool wrapper that counts rentals and returns — the only way to observe the dispose drain.</summary>
    private sealed class CountingPool : ArrayPool<byte>
    {
        private readonly ArrayPool<byte> _inner = ArrayPool<byte>.Shared;
        private int _rented;
        private int _returned;

        public int Rented => Volatile.Read(ref _rented);

        public int Returned => Volatile.Read(ref _returned);

        public override byte[] Rent(int minimumLength)
        {
            Interlocked.Increment(ref _rented);
            return _inner.Rent(minimumLength);
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            Interlocked.Increment(ref _returned);
            _inner.Return(array, clearArray);
        }
    }

    /// <summary>
    /// A transport that closes with records still queued must hand their pooled buffers back and
    /// drop the pending accounting. Otherwise a connection that dies with a full queue strands up
    /// to <c>MaxPendingRecords</c> rentals (default 256) / 1 MB in the pool, where nothing can ever
    /// reclaim them.
    /// </summary>
    [Fact]
    public void Dispose_ReturnsQueuedRecordBuffers_AndClearsPendingAccounting()
    {
        CountingPool pool = new();
        RudpDtlsTransport transport = new(new RudpTlsOptions(), pool);

        for (int i = 0; i < 3; i++)
        {
            transport.InjectRecord(new byte[] { 23, 0xFE, 0xFD, 0x00, 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00, 0x01, 0x00 });
        }

        Assert.Equal(3, transport.PendingRecordCount);
        Assert.Equal(3, pool.Rented);

        transport.Dispose(); // the host-teardown path — not a Receive that empties the queue

        Assert.Equal(0, transport.PendingRecordCount); // nobody can read these records any more
        Assert.Equal(3, pool.Returned); // and every pooled buffer went back
    }
}
