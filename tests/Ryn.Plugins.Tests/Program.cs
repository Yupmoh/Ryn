namespace Ryn.Plugins.Tests;

/// <summary>
/// Entry point for helper processes that tests start when they need a second host process. The test runner loads
/// this assembly without calling it.
/// </summary>
internal static class Program
{
    public static async Task<int> Main(string[] args) => args switch
    {
        [SidecarLifecycleTests.RecordKeepRunningSidecarCommand, var lockRoot] =>
            await SidecarLifecycleTests.RecordKeepRunningSidecarAsync(lockRoot),
        _ => 2,
    };
}
