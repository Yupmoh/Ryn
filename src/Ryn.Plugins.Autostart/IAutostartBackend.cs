namespace Ryn.Plugins.Autostart;

/// <summary>
/// Platform contract for the launch-at-login entry. Implementations only write a file or registry value,
/// so registration takes effect at the next login and never starts the app now.
/// </summary>
internal interface IAutostartBackend
{
    /// <summary>Creates or replaces the entry. Idempotent.</summary>
    /// <param name="entryName">Validated entry identity: the plist or desktop-entry file name, or the Run
    /// value name.</param>
    /// <param name="executablePath">The executable to launch.</param>
    /// <param name="args">Arguments to launch it with.</param>
    /// <param name="displayName">Human-readable name, used where the format has one (the desktop entry).</param>
    public void Enable(string entryName, string executablePath, IReadOnlyList<string> args, string displayName);

    /// <summary>Removes the entry; a no-op when it does not exist.</summary>
    public void Disable(string entryName);

    /// <summary>Whether the entry exists.</summary>
    public bool IsEnabled(string entryName);
}

internal static class AutostartBackendSelector
{
    /// <summary>Creates the backend for the running OS.</summary>
    /// <exception cref="PlatformNotSupportedException">The OS has no supported autostart mechanism.</exception>
    internal static IAutostartBackend Create() =>
        OperatingSystem.IsMacOS() ? new LaunchAgentAutostartBackend()
        : OperatingSystem.IsLinux() ? new XdgAutostartBackend()
        : OperatingSystem.IsWindows() ? new RunKeyAutostartBackend()
        : throw new PlatformNotSupportedException("Launch at login is not supported on this platform.");
}
