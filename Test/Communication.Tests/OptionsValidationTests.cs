using Communication.Network.RUDP;
using Communication.Network.TCP;
using Communication.Shared.Framing;
using Communication.Shared.Messages;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// Validation contract of the public options surface — invalid values must be rejected at set
/// time. (If a regression refactor quietly loosens validation, the contract changes — pinned
/// here.)
/// </summary>
public class OptionsValidationTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void TcpTransportOptions_MaxConnections_RejectsNonPositive(int value)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new TcpTransportOptions { MaxConnections = value });

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void TcpTransportOptions_ConnectTimeout_RejectsNonPositive(int value)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new TcpTransportOptions { ConnectTimeout = value });

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void RudpTransportOptions_MaxConnections_RejectsNonPositive(int value)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new RudpTransportOptions { MaxConnections = value });

    /// <summary>
    /// Safe-by-default option surface (R3/R4/R5/R7): the public-internet ceilings are on out of the
    /// box, the insecure plaintext opt-in is off, and the LiteNetLib reassembly default is left
    /// alone unless the app asks. (A regression that flips a default is a security regression.)
    /// </summary>
    [Fact]
    public void RudpTransportOptions_Defaults_AreSafe()
    {
        var options = new RudpTransportOptions();
        Assert.Equal(RudpTransportOptions.DefaultMaxConnections, options.MaxConnections);
        Assert.Equal(1000, options.MaxConnections);
        Assert.Null(options.MaxConnectionsPerIp); // no per-address ceiling by default
        Assert.Equal(RudpTransportOptions.DefaultMaxPendingReliablePackets, options.MaxPendingReliablePackets);
        Assert.Equal(2048, options.MaxPendingReliablePackets);
        Assert.False(options.AllowInsecurePlaintextDefaults); // plaintext + public default key must fail closed
        Assert.Null(options.MaxFragmentsCount); // LiteNetLib's reassembly cap stays untouched
    }

    [Fact]
    public void RudpTransportOptions_ExplicitNull_StillAllowed()
    {
        // The ceilings default to values but can be lifted explicitly (null = unlimited/off).
        var options = new RudpTransportOptions { MaxConnections = null, MaxPendingReliablePackets = null };
        Assert.Null(options.MaxConnections);
        Assert.Null(options.MaxPendingReliablePackets);
        Assert.Equal(4, new RudpTransportOptions { MaxConnectionsPerIp = 4, MaxFragmentsCount = 4 }.MaxConnectionsPerIp);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void RudpTransportOptions_MaxConnectionsPerIp_RejectsNonPositive(int value)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new RudpTransportOptions { MaxConnectionsPerIp = value });

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void RudpTransportOptions_MaxPendingReliablePackets_RejectsNonPositive(int value)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new RudpTransportOptions { MaxPendingReliablePackets = value });

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void RudpTransportOptions_MaxFragmentsCount_RejectsNonPositive(int value)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new RudpTransportOptions { MaxFragmentsCount = value });

    [Theory]
    [InlineData(0)]
    [InlineData(-100)]
    public void RudpTransportOptions_DisconnectTimeout_RejectsNonPositive(int value)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new RudpTransportOptions { DisconnectTimeout = value });

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void RudpTransportOptions_ConnectTimeout_RejectsNonPositive(int value)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new RudpTransportOptions { ConnectTimeout = value });

    [Fact]
    public void RudpTransportOptions_ConnectionKey_NullOrEmpty_Rejected()
    {
        Assert.Throws<ArgumentNullException>(() => new RudpTransportOptions { ConnectionKey = null! });
        Assert.Throws<ArgumentException>(() => new RudpTransportOptions { ConnectionKey = "" });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void MessageQueueOptions_MaxPendingMessages_RejectsNonPositive(int value)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new MessageQueueOptions { MaxPendingMessages = value });

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void MessageQueueOptions_CoalesceLimitBytes_RejectsNonPositive(int value)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new MessageQueueOptions { CoalesceLimitBytes = value });

    [Theory]
    [InlineData(-1)]
    public void MessageQueueOptions_FrameTimeout_RejectsNegative(long ticks)
        => Assert.Throws<ArgumentOutOfRangeException>(
            () => new MessageQueueOptions { FrameTimeout = TimeSpan.FromTicks(ticks) });

    /// <summary>
    /// CancelAfter (and Timer) take a uint millisecond count: a timeout above ~49.7 days throws on the
    /// first frame and drops every connection, so it is rejected at set time instead (COM-ARCH-024).
    /// </summary>
    [Fact]
    public void MessageQueueOptions_Timeouts_RejectAboveTheTimerLimit()
    {
        Assert.Equal(
            MessageQueueOptions.MaxTimeoutLimit,
            new MessageQueueOptions { FrameTimeout = MessageQueueOptions.MaxTimeoutLimit }.FrameTimeout);
        Assert.Equal(
            MessageQueueOptions.MaxTimeoutLimit,
            new MessageQueueOptions { IdleTimeout = MessageQueueOptions.MaxTimeoutLimit }.IdleTimeout);

        TimeSpan above = MessageQueueOptions.MaxTimeoutLimit + TimeSpan.FromMilliseconds(1);
        Assert.Throws<ArgumentOutOfRangeException>(() => new MessageQueueOptions { FrameTimeout = above });
        Assert.Throws<ArgumentOutOfRangeException>(() => new MessageQueueOptions { IdleTimeout = above });
    }

    [Fact]
    public void MessageQueueOptions_MaxFrameLength_RejectsOutOfRange()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new MessageQueueOptions { MaxFrameLength = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new MessageQueueOptions { MaxFrameLength = -1 });
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new MessageQueueOptions { MaxFrameLength = LengthPrefixFramer.MaxFrameLength + 1 });
    }

    [Fact]
    public void RudpTlsOptions_MaxReassembledMessageLength_Defaults_And_Validates()
    {
        var options = new RudpTlsOptions();
        Assert.Equal(RudpTlsOptions.DefaultMaxReassembledMessageLength, options.MaxReassembledMessageLength);
        Assert.Throws<ArgumentOutOfRangeException>(() => options.MaxReassembledMessageLength = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => options.MaxReassembledMessageLength = 64 * 1024 * 1024 + 1);
    }
}
