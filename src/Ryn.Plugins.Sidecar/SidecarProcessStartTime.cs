using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace Ryn.Plugins.Sidecar;

/// <summary>
/// Reads when a process started from the operating system on every call. <see cref="Process.StartTime"/> is cached
/// per <see cref="Process"/> object, so it cannot show whether a retained PID still names the launched process.
/// </summary>
internal static class SidecarProcessStartTime
{
    private const int LinuxStartTimeField = 22;

    /// <summary>
    /// Reads a stamp that is fixed for the life of a process and changes when its PID is reused: clock ticks after
    /// boot on Linux (field 22 of /proc/&lt;pid&gt;/stat, unaffected by wall-clock changes) and the kernel-recorded
    /// start time in UTC ticks elsewhere. Stamps are only comparable on the same machine and platform.
    /// </summary>
    internal static bool TryReadStamp(int processId, out long stamp)
    {
        if (OperatingSystem.IsLinux())
            return TryReadLinuxStartTicks(processId, out stamp);

        stamp = 0;
        try
        {
            // A new Process object reads the kernel record (proc_pidinfo on macOS, GetProcessTimes on Windows).
            using var process = Process.GetProcessById(processId);
            stamp = process.StartTime.ToUniversalTime().Ticks;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or
            NotSupportedException)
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
}
