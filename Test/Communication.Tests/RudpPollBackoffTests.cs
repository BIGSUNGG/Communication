using Communication.Network.RUDP;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// Poll cadence contract (R9/REG-5): traffic always polls at 1ms — the backoff is only reachable
/// through a sustained quiet streak with live channels, and one event drops it straight back to 1ms.
/// These assertions are the latency budget: change them only together with the ceiling comment in
/// <c>RudpNetHost</c>.
/// </summary>
public class RudpPollBackoffTests
{
    private const int ActiveMs = 1; // traffic — low latency
    private const int IdleMs = 15; // no channels at all: a connect request can wait
    private const int BackoffCapMs = 5; // sustained silence with live channels
    private const int QuietCyclesPerStep = 100; // ~100ms of silence at 1ms before the first step

    [Fact]
    public void NoChannels_PollsAtIdleInterval_AndResetsStreak()
    {
        int quietCycles = 5_000;

        Assert.Equal(IdleMs, RudpNetHost.NextPollIntervalMs(hasChannels: false, hadEvents: false, ref quietCycles));
        Assert.Equal(0, quietCycles);
    }

    [Fact]
    public void Event_AlwaysKeepsActiveInterval_EvenWithALongStreak()
    {
        int quietCycles = 10_000;

        // Traffic re-sends, receives, reconnects — every one of them is an event: never backed off.
        for (int i = 0; i < 10; i++)
        {
            Assert.Equal(ActiveMs, RudpNetHost.NextPollIntervalMs(hasChannels: true, hadEvents: true, ref quietCycles));
        }

        Assert.Equal(0, quietCycles);
    }

    [Fact]
    public void QuietStreak_StaysActiveUntilTheStepBoundary_ThenBacksOffToTheCap()
    {
        int quietCycles = 0;

        for (int i = 1; i < QuietCyclesPerStep; i++)
        {
            Assert.Equal(ActiveMs, RudpNetHost.NextPollIntervalMs(hasChannels: true, hadEvents: false, ref quietCycles));
        }

        Assert.Equal(BackoffCapMs, RudpNetHost.NextPollIntervalMs(hasChannels: true, hadEvents: false, ref quietCycles));

        // Capped: a longer silence does not stretch the interval further.
        for (int i = 0; i < 1_000; i++)
        {
            Assert.Equal(BackoffCapMs, RudpNetHost.NextPollIntervalMs(hasChannels: true, hadEvents: false, ref quietCycles));
        }
    }

    [Fact]
    public void AfterBackoff_TheNextEventRestartsTheStreak_SoLoadNeverInheritsTheIdleCeiling()
    {
        int quietCycles = 0;
        for (int i = 0; i < QuietCyclesPerStep + 1; i++)
        {
            RudpNetHost.NextPollIntervalMs(hasChannels: true, hadEvents: false, ref quietCycles);
        }

        // One event after the cap: immediate 1ms, streak cleared.
        Assert.Equal(ActiveMs, RudpNetHost.NextPollIntervalMs(hasChannels: true, hadEvents: true, ref quietCycles));
        Assert.Equal(0, quietCycles);

        // The new quiet streak starts from the short interval again — no residual backoff.
        Assert.Equal(ActiveMs, RudpNetHost.NextPollIntervalMs(hasChannels: true, hadEvents: false, ref quietCycles));
    }
}
