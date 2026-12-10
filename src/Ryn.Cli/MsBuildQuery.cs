using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Ryn.Cli;

/// <summary>
/// Asks MSBuild for properties via <c>--getProperty:</c>, so output directories are resolved against the
/// project's real TargetFramework/Configuration instead of hardcoded <c>bin/&lt;Configuration&gt;/net10.0</c>
/// guesses (CMP-07). With the <c>build</c> verb this is a pure evaluation (about a second, nothing is built);
/// with the <c>publish</c> verb MSBuild also runs the publish target, incrementally, before reporting.
/// </summary>
internal static class MsBuildQuery
{
    private const string DevBuildArguments = "build --nologo -v q";

    /// <summary>
    /// What <c>ryn dev</c> builds and runs: the target framework to pass with <c>-f</c> (null for a
    /// single-target project) and the absolute Debug output directory MSBuild reports for it (null when
    /// the query failed).
    /// </summary>
    internal readonly record struct DevBuildTarget(string? Framework, string? OutputDir);

    /// <summary>
    /// Resolves the directory a just-completed publish wrote to, deterministically, by asking MSBuild for the
    /// evaluated <c>PublishDir</c> with the exact same arguments used for the build (so RID, configuration and
    /// TFM all match what was produced). Returns null only if MSBuild reports nothing and no directory can be
    /// found, so a stale RID-named directory is never silently bundled. The query re-runs the publish
    /// incrementally, so every input of that publish (such as a staged embed zip) must still be in place.
    /// </summary>
    internal static string? ResolvePublishDir(string dotnet, string projectDir, string publishArgs)
    {
        var queried = QueryProperty(dotnet, projectDir, publishArgs, "PublishDir");
        if (!string.IsNullOrEmpty(queried))
        {
            var resolved = Path.Combine(projectDir, NormalizeSeparators(queried));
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
    /// Resolves what <c>ryn dev</c> builds and runs, in one evaluation for a single-target project. A
    /// multi-targeted project's outer evaluation has no <c>TargetFramework</c>, so its <c>OutputPath</c>
    /// lacks the framework folder: the first framework in <c>TargetFrameworks</c> is selected instead and
    /// its output path queried with <c>-f</c>, the same framework the dev build then targets.
    /// </summary>
    internal static DevBuildTarget ResolveDevBuildTarget(string dotnet, string projectDir)
    {
        var properties = QueryProperties(dotnet, projectDir, DevBuildArguments, ["OutputPath", "TargetFramework", "TargetFrameworks"]);
        if (properties is null)
            return default;

        string? framework = null;
        var outputPath = properties.GetValueOrDefault("OutputPath");
        if (string.IsNullOrEmpty(properties.GetValueOrDefault("TargetFramework")) &&
            FirstFramework(properties.GetValueOrDefault("TargetFrameworks")) is { } first)
        {
            framework = first;
            outputPath = QueryProperty(dotnet, projectDir, $"{DevBuildArguments} -f {framework}", "OutputPath");
        }

        return new DevBuildTarget(
            framework,
            string.IsNullOrEmpty(outputPath)
                ? null
                : Path.TrimEndingDirectorySeparator(Path.GetFullPath(NormalizeSeparators(outputPath), projectDir)));
    }

    /// <summary>The first framework listed in a <c>TargetFrameworks</c> value, or null when there is none.</summary>
    internal static string? FirstFramework(string? targetFrameworks)
    {
        if (string.IsNullOrWhiteSpace(targetFrameworks))
            return null;

        foreach (var framework in targetFrameworks.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            return framework;

        return null;
    }

    /// <summary>
    /// Converts a path MSBuild reported into one for this OS. The SDK's default output paths keep a
    /// Windows separator on macOS and Linux (<c>bin\Debug/net11.0/</c>, which MSBuild itself treats as
    /// <c>bin/Debug/net11.0/</c>); combined as-is, the backslash would become part of a file name.
    /// </summary>
    internal static string NormalizeSeparators(string msbuildPath) =>
        OperatingSystem.IsWindows() ? msbuildPath : msbuildPath.Replace('\\', '/');

    /// <summary>
    /// Runs <c>dotnet &lt;arguments&gt; --getProperty:&lt;property&gt;</c> (see the class summary for its cost) and
    /// returns the evaluated property value exactly as MSBuild reports it, or null if the query failed.
    /// </summary>
    internal static string? QueryProperty(string dotnet, string workingDirectory, string arguments, string property)
    {
        var stdout = Run(dotnet, workingDirectory, arguments, [property]);
        if (stdout is null)
            return null;

        // A single --getProperty prints the bare value; take the last non-empty line to skip any preamble.
        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length == 0 ? null : lines[^1];
    }

    /// <summary>
    /// Queries several properties in one evaluation (MSBuild then prints a JSON object) and returns them by
    /// name, or null if the query failed or its output could not be parsed.
    /// </summary>
    private static Dictionary<string, string>? QueryProperties(string dotnet, string workingDirectory, string arguments, string[] properties)
    {
        var stdout = Run(dotnet, workingDirectory, arguments, properties);
        return stdout is null ? null : ParsePropertiesJson(stdout);
    }

    /// <summary>Parses the <c>{"Properties": {...}}</c> object MSBuild prints for several <c>--getProperty</c> switches.</summary>
    internal static Dictionary<string, string>? ParsePropertiesJson(string stdout)
    {
        var start = stdout.IndexOf('{', StringComparison.Ordinal);
        if (start < 0)
            return null;

        try
        {
            using var document = JsonDocument.Parse(stdout.AsMemory(start));
            if (!document.RootElement.TryGetProperty("Properties", out var properties) ||
                properties.ValueKind != JsonValueKind.Object)
                return null;

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in properties.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String)
                    values[property.Name] = property.Value.GetString()!;
            }

            return values;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Run(string dotnet, string workingDirectory, string arguments, string[] properties)
    {
        var commandLine = new StringBuilder(arguments);
        foreach (var property in properties)
            commandLine.Append(" --getProperty:").Append(property);

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = dotnet,
                Arguments = commandLine.ToString(),
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(psi);
            if (process is null)
                return null;

            // Discard stderr as it arrives: reading the two pipes one after the other can deadlock once the
            // unread one fills its buffer.
            process.ErrorDataReceived += static (_, _) => { };
            process.BeginErrorReadLine();
            var stdout = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0 ? stdout : null;
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
        catch (InvalidOperationException) { return null; }
    }
}
