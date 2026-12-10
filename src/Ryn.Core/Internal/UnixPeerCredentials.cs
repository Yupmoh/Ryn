using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Ryn.Core.Internal;

/// <summary>
/// Per-user identity checks for the single-instance channel. The listener drops any connection whose peer
/// user id differs from ours: the 0700 directory and 0600 socket are the first gate, this kernel-reported
/// peer identity is the second. Any failure to read the peer identity fails closed.
/// <para>
/// macOS reads the peer through <c>getpeereid(2)</c>; Linux through <c>SO_PEERCRED</c>, read with the
/// managed raw socket-option API so no struct marshalling is involved.
/// </para>
/// </summary>
[UnsupportedOSPlatform("windows")]
internal static partial class UnixPeerCredentials
{
    /// <summary>The real user id of this process.</summary>
    internal static uint CurrentUserId => getuid();

    internal static bool IsSameUser(Socket socket)
    {
        if (OperatingSystem.IsMacOS())
            return getpeereid(socket.SafeHandle, out var peerUid, out _) == 0 && peerUid == getuid();

        if (OperatingSystem.IsLinux())
        {
            // struct ucred { pid_t pid; uid_t uid; gid_t gid; }: three native-endian 32-bit fields.
            Span<byte> credentials = stackalloc byte[12];
            int length;
            try
            {
                length = socket.GetRawSocketOption(LinuxSolSocket, LinuxPeerCredentialsOption, credentials);
            }
            catch (SocketException)
            {
                return false;
            }

            return length == credentials.Length
                && MemoryMarshal.Read<uint>(credentials[4..]) == getuid();
        }

        return false;
    }

    // SOL_SOCKET is 1 and SO_PEERCRED is 17 on the asm-generic socket ABI (x64, arm64, arm, x86, riscv64,
    // loongarch64, s390x); powerpc defines SO_PEERCRED as 21.
    private const int LinuxSolSocket = 1;

    private static int LinuxPeerCredentialsOption =>
        RuntimeInformation.ProcessArchitecture == Architecture.Ppc64le ? 21 : 17;

    // uid_t getuid(void) and int getpeereid(int, uid_t*, gid_t*): fixed arity, uid_t/gid_t are 32-bit.
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [LibraryImport("libc")]
    private static partial uint getuid();

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [LibraryImport("libc", SetLastError = true)]
    [SupportedOSPlatform("macos")]
    private static partial int getpeereid(SafeSocketHandle socket, out uint uid, out uint gid);
}
