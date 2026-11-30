using System.Net.Sockets;
using Communication.Network.TCP;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// <c>KeepAliveApplicator</c> — pins the contract: disabling (null or Enabled=false) touches
/// nothing, enabling sets the socket keep-alive flag, and every configured value actually reaches
/// the OS (read back through the runtime's getters, so the assert is platform-independent).
/// </summary>
public class KeepAliveApplicatorTests
{
    [Fact]
    public void NullOrDisabledOptions_LeaveSocketUntouched()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        KeepAliveApplicator.Apply(socket, null);
        Assert.Equal(0, (int)(socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive) ?? 0));

        KeepAliveApplicator.Apply(socket, new SocketKeepAliveOptions
        {
            Enabled = false,
            IdleTime = TimeSpan.FromSeconds(1),
        });
        Assert.Equal(0, (int)(socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive) ?? 0));
    }

    [Fact]
    public void Enabled_WithValues_SetsKeepAlive_WithoutThrowing()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        KeepAliveApplicator.Apply(socket, new SocketKeepAliveOptions
        {
            Enabled = true,
            IdleTime = TimeSpan.FromSeconds(1),
            Interval = TimeSpan.FromSeconds(1),
        });

        Assert.Equal(1, (int)(socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive) ?? 0));
    }

    [Fact]
    public void Enabled_WithZeroValues_JustEnablesKeepAlive()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        // IdleTime/Interval default to 0 — an "enable only" request sets just the flag,
        // leaving the detailed values untouched.
        KeepAliveApplicator.Apply(socket, new SocketKeepAliveOptions { Enabled = true });

        Assert.Equal(1, (int)(socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive) ?? 0));
    }

    /// <summary>
    /// COM-PERF-006: the values must reach the OS, not just set the enable flag. The old Unix path
    /// passed Linux option numbers (TCP_KEEPIDLE=4, TCP_KEEPCNT=6, TCP_KEEPINTVL=5) as
    /// <see cref="SocketOptionName"/>; the runtime only translates the managed names (3/17/16) and
    /// rejected the rest with ENOTSUP, which this class deliberately swallows — so the socket kept
    /// the OS defaults (7200s idle, 60 retries) while the docs promised 60s/15s/4. Reading the
    /// values back is the only witness of what the OS actually holds.
    /// </summary>
    [Fact]
    public void Enabled_WithValues_AppliesThemOnThisPlatform()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        KeepAliveApplicator.Apply(socket, new SocketKeepAliveOptions
        {
            Enabled = true,
            IdleTime = TimeSpan.FromSeconds(60),
            Interval = TimeSpan.FromSeconds(15),
            RetryCount = 4,
        });

        Assert.Equal(60, ReadInt(socket, SocketOptionName.TcpKeepAliveTime));
        Assert.Equal(15, ReadInt(socket, SocketOptionName.TcpKeepAliveInterval));
        Assert.Equal(4, ReadInt(socket, SocketOptionName.TcpKeepAliveRetryCount));
    }

    /// <summary>
    /// The documented default (60s idle / 15s interval / 4 retries) is what a default
    /// <see cref="TcpTransportOptions"/> hands the applicator, so the two tests above cover the
    /// whole documented behavior instead of a hand-picked option object.
    /// </summary>
    [Fact]
    public void DefaultOptions_AreTheDocumentedValues()
    {
        var keepAlive = new TcpTransportOptions().KeepAlive;

        Assert.NotNull(keepAlive);
        Assert.True(keepAlive!.Enabled);
        Assert.Equal(TimeSpan.FromSeconds(60), keepAlive.IdleTime);
        Assert.Equal(TimeSpan.FromSeconds(15), keepAlive.Interval);
        Assert.Equal(4, keepAlive.RetryCount);
    }

    private static int ReadInt(Socket socket, SocketOptionName optionName) =>
        (int)(socket.GetSocketOption(SocketOptionLevel.Tcp, optionName)
            ?? throw new InvalidOperationException($"{optionName} returned no value"));
}