using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Communication.IPC.Stream;

/// <summary>
/// Unix-domain-socket path rules shared by <see cref="UdsListener"/> and <see cref="UdsConnector"/>:
/// the platform's <c>sockaddr_un.sun_path</c> byte limit, characters that cannot be a path, and
/// (Unix only) the socket file permission step.
/// </summary>
internal static class UdsPath
{
    // sun_path is 108 bytes including the terminator on Linux/Windows AF_UNIX, 104 on macOS.
    private const int LinuxMaxPathBytes = 107;
    private const int MacOsMaxPathBytes = 103;

    /// <summary>Validates a socket path and returns it unchanged.</summary>
    /// <exception cref="ArgumentNullException">The path is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The path is empty, contains a control character, or exceeds the platform limit.</exception>
    public static string Validate(string? path, string parameterName)
    {
        if (path is null) throw new ArgumentNullException(parameterName);
        if (path.Length == 0) throw new ArgumentException("The unix-domain socket path must not be empty.", parameterName);

        foreach (char character in path)
        {
            if (character == '\0')
            {
                throw new ArgumentException("The unix-domain socket path must not contain a NUL character.", parameterName);
            }

            if (character < ' ')
            {
                throw new ArgumentException(
                    $"The unix-domain socket path must not contain control character U+{(int)character:X4}.",
                    parameterName);
            }
        }

        int bytes = Encoding.UTF8.GetByteCount(path);
        if (bytes > MaxPathBytes)
        {
            throw new ArgumentException(
                $"The unix-domain socket path is {bytes} UTF-8 bytes; the limit on this platform is {MaxPathBytes} bytes " +
                "(sockaddr_un.sun_path). Use a shorter directory or file name.",
                parameterName);
        }

        return path;
    }

    /// <summary>Longest accepted path, in UTF-8 bytes, for the current platform.</summary>
    public static int MaxPathBytes =>
        RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? MacOsMaxPathBytes : LinuxMaxPathBytes;

    /// <summary>
    /// Applies the POSIX mode to the bound socket file. Fails closed: a mode the platform cannot
    /// apply aborts listener start instead of silently leaving the default (umask-derived) mode.
    /// Windows AF_UNIX has no socket file permission, so the call is a no-op there — the listener refuses to
    /// start on Windows instead, because only the parent directory's ACL bounds who can connect (COM-SEC-003).
    /// </summary>
    public static void SetPermissions(string path, int mode) => SetMode(path, mode);

    /// <summary>
    /// Applies a POSIX mode to a file or directory (Unix only; no-op on Windows). Fails closed: when
    /// the mode cannot be applied the caller must not silently keep the umask-derived default.
    /// </summary>
    /// <exception cref="IOException">The <c>chmod</c> call failed (message carries errno).</exception>
    public static void SetMode(string path, int mode)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }

        if (Chmod(path, (uint)mode) != 0)
        {
            int errno = Marshal.GetLastWin32Error();
            throw new IOException(
                $"chmod of '{path}' to mode 0{Convert.ToString(mode, 8)} failed (errno {errno}).");
        }
    }

    [DllImport("libc", SetLastError = true, EntryPoint = "chmod")]
    private static extern int Chmod(string path, uint mode);
}
