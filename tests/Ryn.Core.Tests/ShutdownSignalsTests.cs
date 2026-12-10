using System.Runtime.InteropServices;
using FluentAssertions;
using Ryn.Core.Internal;
using Xunit;

namespace Ryn.Core.Tests;

/// <summary>
/// SIGTERM must stop a Ryn app the way Ctrl+C does. Since .NET 10 the runtime leaves SIGTERM to the
/// operating system, which killed the app on the spot: no orderly shutdown, no ProcessExit handler, and
/// the store plugin lost its debounced writes. The test sends real SIGTERMs to the test process, which
/// survives only because the registration cancels the default action.
/// </summary>
public sealed class ShutdownSignalsTests
{
    private const int SigTerm = 15; // same number on Linux and macOS

    [Fact]
    public async Task Sigterm_IsCanceledAndRequestsShutdownEveryTime()
    {
        if (OperatingSystem.IsWindows())
            return;

        var requests = 0;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (new ShutdownSignals(() =>
        {
            if (Interlocked.Increment(ref requests) == 1)
                first.TrySetResult();
            else
                second.TrySetResult();
        }))
        {
            SendSignal(Environment.ProcessId, SigTerm).Should().Be(0);
            await first.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // A repeat signal during shutdown takes the same path instead of killing the process.
            SendSignal(Environment.ProcessId, SigTerm).Should().Be(0);
            await second.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Volatile.Read(ref requests).Should().Be(2);
    }

    [DllImport("libc", SetLastError = true, EntryPoint = "kill")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SendSignal(int pid, int signal);
}
