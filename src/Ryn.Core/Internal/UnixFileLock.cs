using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Ryn.Core.Internal;

internal enum UnixLockOutcome
{
    /// <summary>This process now holds the exclusive lock.</summary>
    Acquired,

    /// <summary>Another live process holds the lock.</summary>
    HeldByOther,

    /// <summary>The lock file cannot be opened or locked for an unexpected reason; coordination is
    /// unavailable and the caller should degrade rather than fail the launch.</summary>
    Unavailable,
}

/// <summary>
/// Crash-safe advisory exclusive lock used to elect the single-instance primary. The lock is a
/// <c>flock(2)</c> (LOCK_EX | LOCK_NB) on an open file description, so the kernel releases it when the
/// holder exits, cleanly or through SIGKILL: "kill -9 the primary and relaunch" recovers without cleanup.
/// <para>
/// The file is opened through .NET with <see cref="FileShare.None"/>, which on Unix is itself implemented
/// as <c>flock(LOCK_EX | LOCK_NB)</c> and reports a held lock as an <see cref="IOException"/> carrying
/// EWOULDBLOCK. That path also creates the file with an explicit 0600 mode and <c>O_CLOEXEC</c>, so the
/// descriptor never leaks into child processes (a leaked copy would keep the lock alive after the primary
/// died). A raw <c>open(2)</c> P/Invoke is deliberately avoided: <c>open</c> is variadic, and on Apple
/// arm64 variadic arguments travel on the stack, so a fixed-signature import passes a garbage creation mode.
/// </para>
/// <para>
/// .NET treats its own lock as best effort: it skips locking when <c>System.IO.DisableFileLocking</c> is
/// set and ignores flock errors other than EWOULDBLOCK. So after opening, the lock is taken again
/// explicitly on the same descriptor. That call is a no-op when .NET already holds it and makes the
/// election fail closed (held or unavailable) when .NET silently did not lock.
/// </para>
/// </summary>
[UnsupportedOSPlatform("windows")]
internal static partial class UnixFileLock
{
    private const int LockExclusive = 2;     // LOCK_EX
    private const int LockNonBlocking = 4;   // LOCK_NB

    private const int ErrorInterrupted = 4;  // EINTR (macOS and Linux)

    /// <summary>Tries to take the exclusive lock on <paramref name="path"/>, creating the file (mode 0600)
    /// when missing. On <see cref="UnixLockOutcome.Acquired"/> the caller owns <paramref name="handle"/> and
    /// disposes it to release the lock.</summary>
    internal static UnixLockOutcome TryAcquire(string path, out FileStream? handle)
    {
        handle = null;
        FileStream stream;
        try
        {
            stream = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.OpenOrCreate,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
        }
        catch (IOException ex) when (IsWouldBlock(ex.HResult))
        {
            return UnixLockOutcome.HeldByOther;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return UnixLockOutcome.Unavailable;
        }

        while (true)
        {
            if (flock(stream.SafeFileHandle, LockExclusive | LockNonBlocking) == 0)
            {
                handle = stream;
                return UnixLockOutcome.Acquired;
            }

            var errno = Marshal.GetLastPInvokeError();
            if (errno == ErrorInterrupted)
                continue;

            stream.Dispose();
            return IsWouldBlock(errno) ? UnixLockOutcome.HeldByOther : UnixLockOutcome.Unavailable;
        }
    }

    // EWOULDBLOCK (== EAGAIN) is 35 on macOS and 11 on Linux. .NET surfaces the raw errno as the
    // IOException's HResult for a FileShare conflict.
    private static bool IsWouldBlock(int errno) => errno == (OperatingSystem.IsMacOS() ? 35 : 11);

    // int flock(int fd, int operation): fixed arity, so a plain import is ABI-correct on every target.
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [LibraryImport("libc", SetLastError = true)]
    private static partial int flock(SafeFileHandle fd, int operation);
}
