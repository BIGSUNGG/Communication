using System;

namespace Communication.IPC.Stream;

/// <summary>
/// Unix-domain-socket listener (server) security options. Connection limits and the accept loop
/// live in <see cref="UdsListener.Start(IpcTransportOptions?)"/> — the same
/// <see cref="IpcTransportOptions"/> used by the named-pipe stack.
/// </summary>
/// <remarks>
/// <b>The library only binds the path — it does not authenticate the application.</b> The default
/// mode <c>0600</c> restricts the socket file to the current user, but a same-user attacker that
/// can reach the path can still connect; a shared-secret handshake stays the application's
/// responsibility. The parent directory is not created or tightened by the library — for race-free
/// isolation keep it owner-only (<c>0700</c>) as well, because the file exists with its
/// umask-derived mode for the moment between <c>bind</c> and <c>chmod</c>.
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
    /// have no file permission there.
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
