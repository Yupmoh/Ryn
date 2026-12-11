using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Ryn.Plugins.Sidecar;

/// <summary>
/// Reads when a process started from the operating system on every call. <see cref="Process.StartTime"/> is cached
/// per <see cref="Process"/> object, so it cannot show whether a retained PID still names the launched process, and
/// on Linux it adds a boot time that each process estimates differently.
/// </summary>
internal static partial class SidecarProcessStartTime
{
    private const int LinuxStartTimeField = 22;

    // _SC_CLK_TCK in glibc and musl.
    private const int LinuxClockTicksName = 2;

    /// <summary>
    /// Reads a stamp that is fixed for the life of a process and changes when its PID is reused: clock ticks after
    /// boot on Linux (field 22 of /proc/&lt;pid&gt;/stat, unaffected by wall-clock changes) and the kernel-recorded
    /// start time in UTC ticks elsewhere. Stamps are only comparable on the same machine and platform.
    /// </summary>
    internal static bool TryReadStamp(int processId, out long stamp)
    {
        if (OperatingSystem.IsLinux())
            return TryReadLinuxStartTicks(processId, out stamp);

        var read = TryReadKernelStartTimeUtc(processId, out var startTime);
        stamp = startTime.Ticks;
        return read;
    }

    /// <summary>
    /// Reads the start time as <see cref="SidecarProcessIdentity.StartTimeUtc"/> defines it. It is computed only from
    /// values the kernel keeps, so every process on the machine reads the same value for the same process, and it is
    /// truncated to the milliseconds that lock metadata stores. Linux: btime from /proc/stat (whole seconds) plus
    /// field 22 of /proc/&lt;pid&gt;/stat divided by sysconf(_SC_CLK_TCK). btime follows wall-clock steps, so within
    /// one host <see cref="TryReadStamp"/> is the stable comparison. Elsewhere: the kernel-recorded start time
    /// (proc_pidinfo on macOS, GetProcessTimes on Windows).
    /// </summary>
    internal static bool TryReadUtc(int processId, out DateTimeOffset startTimeUtc) =>
        TryRead(processId, out _, out startTimeUtc);

    /// <summary>
    /// Reads <see cref="TryReadStamp"/>'s stamp and <see cref="TryReadUtc"/>'s start time from one kernel record, so
    /// a captured identity cannot mix two reads.
    /// </summary>
    internal static bool TryRead(int processId, out long stamp, out DateTimeOffset startTimeUtc)
    {
        startTimeUtc = default;
        if (!OperatingSystem.IsLinux())
        {
            if (!TryReadKernelStartTimeUtc(processId, out var startTime))
            {
                stamp = 0;
                return false;
            }

            stamp = startTime.Ticks;
            startTimeUtc = TruncateToMilliseconds(new DateTimeOffset(startTime, TimeSpan.Zero));
            return true;
        }

        if (!TryReadLinuxStartTicks(processId, out stamp) || !TryReadLinuxBootTimeSeconds(out var bootSeconds))
            return false;
        var ticksPerSecond = (long)sysconf(LinuxClockTicksName).Value;
        if (ticksPerSecond <= 0)
            return false;

        try
        {
            var start = DateTimeOffset.FromUnixTimeSeconds(checked(bootSeconds + stamp / ticksPerSecond))
                .AddTicks(stamp % ticksPerSecond * TimeSpan.TicksPerSecond / ticksPerSecond);
            startTimeUtc = TruncateToMilliseconds(start);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or OverflowException)
        {
            return false;
        }
    }

    /// <summary>Parses field 22 (starttime, in clock ticks after boot) of a /proc/&lt;pid&gt;/stat line.</summary>
    internal static bool TryParseLinuxStartTicks(ReadOnlySpan<char> stat, out long startTicks)
    {
        startTicks = 0;

        // Field 2 is the command name in parentheses, written verbatim, so it can contain spaces and parentheses.
        // Field 3 onwards follow the last ')'.
        var commandEnd = stat.LastIndexOf(')');
        if (commandEnd < 0)
            return false;

        var fields = stat[(commandEnd + 1)..];
        var field = 2;
        foreach (var range in fields.Split(' '))
        {
            if (field++ == LinuxStartTimeField)
                return long.TryParse(fields[range], NumberStyles.None, CultureInfo.InvariantCulture, out startTicks);
        }

        return false;
    }

    private static bool TryReadKernelStartTimeUtc(int processId, out DateTime startTime)
    {
        try
        {
            // A new Process object reads the kernel record (proc_pidinfo on macOS, GetProcessTimes on Windows).
            using var process = Process.GetProcessById(processId);
            startTime = process.StartTime.ToUniversalTime();
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or
            NotSupportedException)
        {
            startTime = default;
            return false;
        }
    }

    private static bool TryReadLinuxBootTimeSeconds(out long bootSeconds)
    {
        try
        {
            foreach (var line in File.ReadLines("/proc/stat"))
            {
                if (line.StartsWith("btime ", StringComparison.Ordinal))
                    return long.TryParse(line.AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out bootSeconds);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        bootSeconds = 0;
        return false;
    }

    private static DateTimeOffset TruncateToMilliseconds(DateTimeOffset value) =>
        DateTimeOffset.FromUnixTimeMilliseconds(value.ToUnixTimeMilliseconds());

    private static bool TryReadLinuxStartTicks(int processId, out long startTicks)
    {
        string stat;
        try
        {
            stat = File.ReadAllText($"/proc/{processId}/stat");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            startTicks = 0;
            return false;
        }

        return TryParseLinuxStartTicks(stat, out startTicks);
    }

    // long sysconf(int name): not variadic, and C long is pointer-sized on every Linux ABI .NET supports.
    [LibraryImport("libc", EntryPoint = "sysconf")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial CLong sysconf(int name);
}
