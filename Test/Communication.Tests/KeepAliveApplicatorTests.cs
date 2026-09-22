using System.Net.Sockets;
using Communication.Network.TCP;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// <c>KeepAliveApplicator</c> — the only unit in the source with no direct coverage before.
/// Does not verify platform-specific detailed values (IOCTL/raw options); pins the contract
/// only: disabling (null or Enabled=false) touches nothing, enabling sets the socket keep-alive
/// flag and never throws.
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
}