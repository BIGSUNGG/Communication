using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Threading;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// Contract pins for <see cref="SignalGate"/> — consecutive signals collapse to a single
/// permit, reset/re-signal conditions, Dispose release.
/// This is the wakeup basis of the send/dispatch loops; fixes the direct contract of a public
/// type that previously had only indirect coverage.
/// </summary>
public class SignalGateTests
{
    [Fact]
    public async Task Signal_WakesWaiter()
    {
        using SignalGate gate = new();
        Task wait = gate.WaitAsync(CancellationToken.None);
        Assert.False(wait.IsCompleted); // still waiting

        gate.Signal();
        await wait.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Signal_BeforeWait_PermitLatches()
    {
        using SignalGate gate = new();
        gate.Signal(); // signals before any waiter

        // The semaphore (0,1) permit latches — the later wait passes immediately.
        await gate.WaitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task RepeatedSignal_CollapsesToSinglePermit()
    {
        using SignalGate gate = new();

        Task first = gate.WaitAsync(CancellationToken.None);
        gate.Signal();
        gate.Signal();
        gate.Signal(); // consecutive signals — collapse to one permit

        await first.WaitAsync(TimeSpan.FromSeconds(5));

        Task second = gate.WaitAsync(CancellationToken.None);
        Assert.NotEqual(
            second,
            await Task.WhenAny(second, Task.Delay(200))); // the second waiter is not released (no lossless amplification)
    }

    [Fact]
    public async Task ResetAndResignalIf_TrueCondition_SignalsAgain()
    {
        using SignalGate gate = new();

        Task first = gate.WaitAsync(CancellationToken.None);
        gate.Signal();
        await first.WaitAsync(TimeSpan.FromSeconds(5));

        // Condition true — clear pending and re-signal: wakes the next waiter.
        gate.ResetPendingAndResignalIf(() => true);
        await gate.WaitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ResetAndResignalIf_FalseCondition_DoesNotSignal()
    {
        using SignalGate gate = new();

        Task first = gate.WaitAsync(CancellationToken.None);
        gate.Signal();
        await first.WaitAsync(TimeSpan.FromSeconds(5));

        gate.ResetPendingAndResignalIf(() => false);
        Task next = gate.WaitAsync(CancellationToken.None);
        Assert.NotEqual(
            next,
            await Task.WhenAny(next, Task.Delay(200))); // no spurious wakeup
    }

    [Fact]
    public async Task Dispose_CompletesPendingWaiter_ThenSubsequentWaitsThrow()
    {
        SignalGate gate = new();
        Task pending = gate.WaitAsync(CancellationToken.None);

        gate.Dispose();

        // The in-flight waiter releases (the loop escapes); subsequent waits throw immediately
        // — the premise of the loops' OCE/ODE catch paths.
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => gate.WaitAsync(CancellationToken.None));
    }
}
