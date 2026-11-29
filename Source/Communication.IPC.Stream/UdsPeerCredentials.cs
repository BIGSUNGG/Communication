using System;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Communication.IPC.Stream;

/// <summary>
/// Operating-system identity of the process on the other end of a unix-domain socket connection.
/// Available on Linux (<c>SO_PEERCRED</c>) and macOS/BSD (<c>getpeereid</c>); Windows AF_UNIX does
/// not expose it, so <see cref="TryGet"/> returns <c>false</c> there.
/// </summary>
/// <remarks>
/// Identity is fixed when the connection is established (the kernel records the credentials at
/// <c>connect</c> time), so a check made after accept cannot be raced by a hand-off to another
/// process. It authenticates an account, not an application — anything running as that account
/// passes the same check.
/// </remarks>
public readonly struct UdsPeerCredentials
{
    internal UdsPeerCredentials(int processId, uint userId, uint groupId)
    {
        ProcessId = processId;
        UserId = userId;
        GroupId = groupId;
    }

    /// <summary>Peer process id; <c>0</c> where the platform does not expose it (macOS/BSD).</summary>
    public int ProcessId { get; }

    /// <summary>Effective user id of the peer.</summary>
    public uint UserId { get; }

    /// <summary>Effective group id of the peer.</summary>
    public uint GroupId { get; }

    /// <summary>Reads the peer credentials of a connected unix-domain socket.</summary>
    /// <returns><c>false</c> when the platform does not support it or the query fails.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="socket"/> is <c>null</c>.</exception>
    public static bool TryGet(Socket socket, out UdsPeerCredentials credentials)
    {
        if (socket is null) throw new ArgumentNullException(nameof(socket));
        credentials = default;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return false;
        }

        int descriptor = checked((int)socket.Handle.ToInt64());
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            uint length = (uint)Marshal.SizeOf<LinuxCredentials>();
            if (GetSocketOption(descriptor, SolSocket, SoPeerCredentials, out LinuxCredentials linux, ref length) != 0)
            {
                return false;
            }

            credentials = new UdsPeerCredentials(linux.ProcessId, linux.UserId, linux.GroupId);
            return true;
        }

        if (GetPeerId(descriptor, out uint userId, out uint groupId) != 0)
        {
            return false;
        }

        credentials = new UdsPeerCredentials(0, userId, groupId);
        return true;
    }

    private const int SolSocket = 1;
    private const int SoPeerCredentials = 17;

    [StructLayout(LayoutKind.Sequential)]
    private struct LinuxCredentials
    {
        public int ProcessId;
        public uint UserId;
        public uint GroupId;
    }

    [DllImport("libc", SetLastError = true, EntryPoint = "getsockopt")]
    private static extern int GetSocketOption(
        int socket, int level, int optionName, out LinuxCredentials credentials, ref uint length);

    [DllImport("libc", SetLastError = true, EntryPoint = "getpeereid")]
    private static extern int GetPeerId(int socket, out uint userId, out uint groupId);
}
