using System.Diagnostics;
using FluentAssertions;
using Ryn.Cli.Commands;
using Xunit;

namespace Ryn.Cli.Tests;

/// <summary>
/// How `ryn dev` stops the app on a C# restart and on exit. It used to SIGKILL the whole tree, which skips
/// every exit handler: the store plugin's flush of its last debounced writes never ran. A shell script
/// stands in for the app on Unix (Windows closes the main window instead, which a script cannot model).
/// </summary>
public sealed class DevAppStopTests : IDisposable
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(10);

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("ryn-dev-stop-");

    public void Dispose() => _dir.Delete(recursive: true);

    [Fact]
    public void StopProcessTree_RunsTheExitHandlerAndStopsWhatTheProcessLeftRunning()
    {
        if (OperatingSystem.IsWindows())
            return;

        var flushed = Path.Combine(_dir.FullName, "flushed");
        var childPidFile = Path.Combine(_dir.FullName, "child.pid");
        // A background job in a non-interactive shell ignores SIGINT, so it outlives the shell's exit.
        using var process = StartShell($"trap 'echo done > \"{flushed}\"; exit 0' INT; sleep 60 & echo $! > \"{childPidFile}\"; wait");
        var child = WaitForPid(childPidFile);

        DevCommand.StopProcessTree(process);

        process.HasExited.Should().BeTrue();
        File.Exists(flushed).Should().BeTrue("the process must get to run its exit handler instead of being killed");
        WaitUntilGone(child).Should().BeTrue("a child the process left running must not outlive ryn dev");
    }

    [Fact]
    public void StopProcessTree_ProcessThatIgnoresTheRequest_IsKilledWithItsTree()
    {
        if (OperatingSystem.IsWindows())
            return;

        var childPidFile = Path.Combine(_dir.FullName, "child.pid");
        using var process = StartShell($"trap '' INT; sleep 60 & echo $! > \"{childPidFile}\"; wait");
        var child = WaitForPid(childPidFile);

        DevCommand.StopProcessTree(process);

        process.HasExited.Should().BeTrue("a process that does not close in time is killed");
        WaitUntilGone(child).Should().BeTrue();
    }

    private static Process StartShell(string script) =>
        Process.Start(new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", script }, UseShellExecute = false })
        ?? throw new InvalidOperationException("could not start /bin/sh");

    private static int WaitForPid(string pidFile)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Generous)
        {
            if (File.Exists(pidFile) && int.TryParse(File.ReadAllText(pidFile).Trim(), out var pid))
                return pid;
            Thread.Sleep(20);
        }

        throw new TimeoutException("the shell never reported its child pid");
    }

    private static bool WaitUntilGone(int pid)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Generous)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited)
                    return true;
            }
            catch (ArgumentException)
            {
                return true;
            }

            Thread.Sleep(50);
        }

        return false;
    }
}
