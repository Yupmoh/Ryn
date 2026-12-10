using System.Diagnostics;
using System.Runtime.Versioning;

namespace Ryn.Plugins.Autostart;

/// <summary>
/// Windows launch at login through a value under <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>:
/// the value name is the entry name and the data is the command line Explorer runs at the next login.
/// Per-user, no elevation. The registry is edited with <c>reg.exe</c>, as the deep-link registration does.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class RunKeyAutostartBackend : IAutostartBackend
{
    private const string RunKey = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run";
    private static readonly TimeSpan RegTimeout = TimeSpan.FromSeconds(10);

    public void Enable(string entryName, string executablePath, IReadOnlyList<string> args, string displayName)
    {
        var data = AutostartPaths.BuildRunKeyValue(executablePath, args);
        var exitCode = RunReg("add", RunKey, "/v", entryName, "/t", "REG_SZ", "/d", data, "/f");
        if (exitCode != 0)
            throw new InvalidOperationException($"reg add failed with exit code {exitCode}.");
    }

    public void Disable(string entryName)
    {
        if (!IsEnabled(entryName))
            return;
        var exitCode = RunReg("delete", RunKey, "/v", entryName, "/f");
        if (exitCode != 0)
            throw new InvalidOperationException($"reg delete failed with exit code {exitCode}.");
    }

    // reg query exits 0 only when the value exists.
    public bool IsEnabled(string entryName) => RunReg("query", RunKey, "/v", entryName) == 0;

    private static int RunReg(params string[] arguments)
    {
        var psi = new ProcessStartInfo("reg")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
            psi.ArgumentList.Add(argument);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("reg.exe could not be started.");
        // Drain both pipes so a chatty reg.exe can never block on a full pipe.
        process.OutputDataReceived += static (_, _) => { };
        process.ErrorDataReceived += static (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        if (!process.WaitForExit(RegTimeout))
        {
            process.Kill();
            throw new TimeoutException($"reg.exe did not finish within {RegTimeout.TotalSeconds} seconds.");
        }

        return process.ExitCode;
    }
}
