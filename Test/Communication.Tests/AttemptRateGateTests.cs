using System.Diagnostics;
using System.Net;
using Communication.Network.RUDP;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// Contract pins for <see cref="AttemptRateGate"/> (R4 rate axis): the bucket admits its burst,
/// refuses the next attempt, and refills with time. The clock is injected so the window is
/// exercised without sleeping — the wall-clock wiring is covered by
/// <c>RudpPerIpCapTests.AttemptRate_…</c>.
/// </summary>
public class AttemptRateGateTests
{
    private sealed class FakeClock
    {
        internal long Now;

        internal long Timestamp() => Now;

        internal void AdvanceSeconds(double seconds) => Now += (long)(seconds * Stopwatch.Frequency);
    }

    [Fact]
    public void BelowTheRate_AdmitsTheBurst_AndRefusesTheNextAttempt()
    {
        FakeClock clock = new();
        AttemptRateGate gate = new(attemptsPerSecond: 3, clock.Timestamp);
        IPAddress address = IPAddress.Parse("10.0.0.1");

        Assert.True(gate.TryAcquire(address));
        Assert.True(gate.TryAcquire(address));
        Assert.True(gate.TryAcquire(address));
        Assert.False(gate.TryAcquire(address));
    }

    [Fact]
    public void RefusedAttempt_IsAdmittedAfterTheWindowRefills()
    {
        FakeClock clock = new();
        AttemptRateGate gate = new(attemptsPerSecond: 2, clock.Timestamp);
        IPAddress address = IPAddress.Parse("10.0.0.2");

        Assert.True(gate.TryAcquire(address));
        Assert.True(gate.TryAcquire(address));
        Assert.False(gate.TryAcquire(address));

        clock.AdvanceSeconds(1); // one second of refill = the full burst for a 2/s rate
        Assert.True(gate.TryAcquire(address));
    }

    [Fact]
    public void SubOnePerSecondRate_StillAdmitsOneBurstAttempt()
    {
        FakeClock clock = new();
        AttemptRateGate gate = new(attemptsPerSecond: 0.001, clock.Timestamp);
        IPAddress address = IPAddress.Parse("10.0.0.3");

        Assert.True(gate.TryAcquire(address));
        clock.AdvanceSeconds(10); // 0.01 tokens — still under the single-token burst
        Assert.False(gate.TryAcquire(address));
    }

    [Fact]
    public void SeparateAddresses_HaveSeparateBuckets()
    {
        FakeClock clock = new();
        AttemptRateGate gate = new(attemptsPerSecond: 1, clock.Timestamp);

        Assert.True(gate.TryAcquire(IPAddress.Parse("10.0.0.4")));
        Assert.False(gate.TryAcquire(IPAddress.Parse("10.0.0.4")));
        Assert.True(gate.TryAcquire(IPAddress.Parse("10.0.0.5")));
    }

    [Fact]
    public void DistinctAddressFlood_KeepsTheTableBounded_AndStillRefuses()
    {
        FakeClock clock = new();
        AttemptRateGate gate = new(attemptsPerSecond: 1, clock.Timestamp);

        for (int i = 0; i < AttemptRateGate.MaxTrackedAddresses; i++)
        {
            Assert.True(gate.TryAcquire(new IPAddress(new byte[] { 10, (byte)(i >> 16), (byte)(i >> 8), (byte)i })));
        }

        Assert.Equal(AttemptRateGate.MaxTrackedAddresses, gate.TrackedAddresses);

        // Beyond the bound, unseen addresses share one overflow bucket: memory stays bounded and the
        // flood is still rate limited instead of being admitted for free.
        IPAddress firstOverflow = new(new byte[] { 11, 0, 0, 1 });
        IPAddress secondOverflow = new(new byte[] { 11, 0, 0, 2 });
        Assert.True(gate.TryAcquire(firstOverflow));
        Assert.False(gate.TryAcquire(secondOverflow));
        Assert.Equal(AttemptRateGate.MaxTrackedAddresses, gate.TrackedAddresses);
    }

    [Fact]
    public void IdleAddresses_AreEvicted_SoTheSharedBucketCannotChokeEveryNewPeer()
    {
        FakeClock clock = new();
        AttemptRateGate gate = new(attemptsPerSecond: 4, clock.Timestamp);

        for (int i = 0; i < AttemptRateGate.MaxTrackedAddresses; i++)
        {
            Assert.True(gate.TryAcquire(new IPAddress(new byte[] { 10, (byte)(i >> 16), (byte)(i >> 8), (byte)i })));
        }

        // Silence refills every tracked bucket: none of them holds state worth keeping.
        clock.AdvanceSeconds(1);

        // An attacker with fresh source addresses spends the shared overflow bucket...
        for (int i = 0; i < 4; i++)
        {
            Assert.True(gate.TryAcquire(new IPAddress(new byte[] { 11, 0, 0, (byte)(i + 1) })));
        }

        // ...and a peer that appears now must still get a bucket of its own. Without eviction it would
        // land in the drained shared bucket and be refused, so 4096 spoofed sources would silence every
        // new address for as long as the attacker keeps spending.
        Assert.True(gate.TryAcquire(new IPAddress(new byte[] { 12, 0, 0, 1 })));
        Assert.True(gate.TrackedAddresses <= AttemptRateGate.MaxTrackedAddresses);
    }

    [Fact]
    public void SaturatedTable_CostsTheSameProbesPerAttempt_NoMatterHowFullItIs()
    {
        // COM-F5-01: a spoofed flood keeps the table saturated with drained buckets, so the eviction
        // path must not scale with the table. 200 fresh addresses on a full, permanently drained table
        // may not inspect more than the per-attempt budget.
        FakeClock clock = new();
        AttemptRateGate gate = new(attemptsPerSecond: 1, clock.Timestamp);

        for (int i = 0; i < AttemptRateGate.MaxTrackedAddresses; i++)
        {
            Assert.True(gate.TryAcquire(new IPAddress(new byte[] { 10, (byte)(i >> 16), (byte)(i >> 8), (byte)i })));
        }

        clock.AdvanceSeconds(0.5); // buckets stay below full capacity: nothing is reclaimable

        long before = gate.EvictionProbes;
        for (int i = 0; i < 200; i++)
        {
            gate.TryAcquire(new IPAddress(new byte[] { 11, (byte)(i >> 8), (byte)i, 1 }));
        }

        long probes = gate.EvictionProbes - before;
        Assert.True(probes <= 200L * AttemptRateGate.ProbeBudget, $"probes={probes} must stay within 200 x {AttemptRateGate.ProbeBudget}");
        Assert.Equal(AttemptRateGate.MaxTrackedAddresses, gate.TrackedAddresses);
    }

    [Fact]
    public void SaturatedTable_DoesOneFullSweepEvery256Misses()
    {
        // COM-F6-01: the per-attempt budget only reclaims inside its window, so the periodic full
        // sweep is what eventually frees a drained head. Nothing refills here (the clock never
        // advances), so the sweep is observable only as probes — remove it and this drops to 256x8.
        FakeClock clock = new();
        AttemptRateGate gate = new(attemptsPerSecond: 1, clock.Timestamp);

        for (int i = 0; i < AttemptRateGate.MaxTrackedAddresses; i++)
        {
            Assert.True(gate.TryAcquire(new IPAddress(new byte[] { 10, (byte)(i >> 16), (byte)(i >> 8), (byte)i })));
        }

        clock.AdvanceSeconds(0.5); // buckets stay below full capacity: nothing is reclaimable

        long before = gate.EvictionProbes;
        for (int i = 0; i < 256; i++)
        {
            gate.TryAcquire(new IPAddress(new byte[] { 11, (byte)(i >> 8), (byte)i, 1 }));
        }

        long probes = gate.EvictionProbes - before;
        Assert.True(probes >= AttemptRateGate.MaxTrackedAddresses, $"probes={probes} must contain one full sweep of {AttemptRateGate.MaxTrackedAddresses}");
        Assert.True(probes <= 255L * AttemptRateGate.ProbeBudget + AttemptRateGate.MaxTrackedAddresses, $"probes={probes} must be 255 budgets plus a single sweep");
        Assert.Equal(AttemptRateGate.MaxTrackedAddresses, gate.TrackedAddresses);
    }
}
