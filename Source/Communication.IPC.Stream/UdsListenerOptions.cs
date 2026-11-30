using System;

namespace Communication.IPC.Stream;

/// <summary>
/// Unix-domain-socket listener (server) security options. Connection limits and the accept loop
/// live in <see cref="UdsListener.Start(IpcTransportOptions?)"/> — the same
/// <see cref="IpcTransportOptions"/> used by the named-pipe stack.
/// </summary>
/// <remarks>
/// <b>The library only binds the path — it does not authenticate the application.</b> On Unix the
/// default mode <c>0600</c> restricts the socket file to the current user, but a same-user attacker
/// that can reach the path can still connect; a shared-secret handshake stays the application's
/// responsibility. The parent directory is not created or tightened by the library — for race-free
/// isolation keep it owner-only (<c>0700</c>) as well, because the file exists with its
/// umask-derived mode for the moment between <c>bind</c> and <c>chmod</c>.
/// <para>
/// <b>Windows has no such boundary:</b> AF_UNIX sockets carry no POSIX file modes, so the accounts that
/// can connect are exactly those the ACL on the socket path's parent directory grants — inherited and
/// silent, with nothing in the library to see it. <see cref="UdsListener.Start(IpcTransportOptions?)"/>
/// therefore refuses to bind on Windows until the application accepts that boundary with
/// <see cref="AllowAnyLocalUser"/> (fail-closed, the same pattern as the RUDP listener's
/// <c>AllowInsecurePlaintextDefaults</c>).
/// </para>
/// </remarks>
public sealed class UdsListenerOptions
{
    /// <summary>Default socket file mode — <c>0600</c> (owner read/write only).</summary>
    public const int DefaultSocketFilePermissions = 0x180;

    private int _socketFilePermissions = DefaultSocketFilePermissions;
    private uint? _requiredPeerUserId;

    /// <summary>
    /// POSIX mode applied to the bound socket file, default <see cref="DefaultSocketFilePermissions"/>
    /// (<c>0600</c>). Granting group/other access widens the set of accounts that can connect, so do
    /// it only for a deliberate multi-user deployment. <b>Ignored on Windows</b> — AF_UNIX sockets
    /// have no file permission there, which is why <see cref="AllowAnyLocalUser"/> is required to start.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is outside <c>0</c>–<c>0777</c>.</exception>
    public int SocketFilePermissions
    {
        get => _socketFilePermissions;
        set
        {
            if (value < 0 || value > 0x1FF)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value), value, "SocketFilePermissions must be a POSIX mode between 0 and 0777 (octal).");
            }

            _socketFilePermissions = value;
        }
    }

    /// <summary>
    /// Windows only: accepts that an AF_UNIX socket bound there is reachable by every local account the
    /// parent directory's ACL allows, because the socket file has no permission bits.
    /// <see cref="UdsListener.Start(IpcTransportOptions?)"/> throws
    /// <see cref="PlatformNotSupportedException"/> on Windows unless this is <c>true</c>; ignored on Unix,
    /// where <see cref="SocketFilePermissions"/> applies.
    /// </summary>
    /// <remarks>
    /// Threat model: the reachable set is the parent directory's DACL, not the process's identity — a path
    /// under a directory others can traverse (a default <c>C:\ProgramData</c> ACL, a shared drive) lets
    /// those accounts connect to the channel. Bind under a per-user directory (<c>%LOCALAPPDATA%</c>, or a
    /// directory whose ACL was tightened to the service account) and keep a shared-secret handshake in the
    /// protocol. For a single-user boundary the named-pipe stack is the better Windows transport —
    /// <c>IpcListenerOptions.CurrentUserOnly</c> is enforced by the kernel.
    /// </remarks>
    public bool AllowAnyLocalUser { get; set; }

    /// <summary>
    /// When set, an accepted connection is closed unless the kernel reports this effective user id
    /// for the peer (<c>SO_PEERCRED</c> on Linux, <c>getpeereid</c> on macOS/BSD). <c>null</c>
    /// (default) accepts any peer the path permission allows — the existing behavior. Rejections are
    /// counted as <c>communication.connect.rejected</c> with reason <c>peer_credentials</c>.
    /// </summary>
    /// <remarks>
    /// Unsupported on Windows AF_UNIX: starting a listener with a non-<c>null</c> value there throws
    /// <see cref="PlatformNotSupportedException"/> instead of silently accepting every peer
    /// (fail-closed). On Unix the check is per connection; a connection accepted before the value
    /// changes keeps the identity it had at accept time.
    /// </remarks>
    public uint? RequiredPeerUserId
    {
        get => _requiredPeerUserId;
        set => _requiredPeerUserId = value;
    }
}
