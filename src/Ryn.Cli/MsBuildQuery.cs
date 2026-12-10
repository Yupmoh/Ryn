using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Ryn.Cli.Commands;
/// <summary>
/// Asks MSBuild for evaluated properties via <c>--getProperty:</c> (a fast evaluation, no rebuild), so
/// output directories are resolved against the project's real TargetFramework/Configuration instead of
/// hardcoded <c>bin/&lt;Configuration&gt;/net10.0</c> guesses (CMP-07).
/// </summary>
internal static class MsBuildQuery
{
    /// <summary>
    /// Resolves the directory a just-completed publish wrote to, deterministically, by asking MSBuild for the
    /// evaluated <c>PublishDir</c> with the exact same arguments used for the build (so RID, configuration and
    /// TFM all match what was produced). Returns null only if MSBuild reports nothing and no directory can be
    /// found, so a stale RID-named directory is never silently bundled.
    /// </summary>
    internal static string? ResolvePublishDir(string dotnet, string projectDir, string publishArgs)
    {
        var queried = QueryProperty(dotnet, projectDir, publishArgs, "PublishDir");
        if (queried is not null)
        {
            var resolved = Path.IsPathRooted(queried) ? queried : Path.Combine(projectDir, queried);
            if (Directory.Exists(resolved))
                return resolved;
        }

        // MSBuild query failed (older SDK, evaluation error) — fall back to the legacy guess so behavior never
        // regresses for the common case, but only return a path that actually exists.
        var releaseDir = Path.Combine(projectDir, "bin", "Release", "net10.0");
        var ridPath = Path.Combine(releaseDir, RuntimeInformation.RuntimeIdentifier, "publish");
        if (Directory.Exists(ridPath))
            return ridPath;
        var nonRid = Path.Combine(releaseDir, "publish");
        return Directory.Exists(nonRid) ? nonRid : null;
    }

    /// <summary>
    /// Runs <c>dotnet &lt;arguments&gt; --getProperty:&lt;property&gt;</c> (a fast evaluation, no rebuild) and
    /// returns the evaluated relative/absolute property value as MSBuild reports it, or null if the query
    /// failed.
    /// </summary>
    internal static string? QueryProperty(string dotnet, string workingDirectory, string arguments, string property)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = dotnet,
                Arguments = arguments + " --getProperty:" + property,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            var process = Process.Start(psi);
            if (process is null) return null;
            var stdout = process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0) return null;

            // --getProperty prints the property value; take the last non-empty line to skip any preamble.
            var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return lines.Length == 0 ? null : lines[^1];
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
        catch (InvalidOperationException) { return null; }
    }
}
