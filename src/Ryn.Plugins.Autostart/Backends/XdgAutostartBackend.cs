using System.Runtime.Versioning;
using System.Text;

namespace Ryn.Plugins.Autostart;

/// <summary>
/// Linux launch at login through an XDG autostart desktop entry in <c>$XDG_CONFIG_HOME/autostart</c>
/// (<c>~/.config/autostart</c> when unset). Desktop environments that implement the XDG Autostart
/// specification (GNOME, KDE Plasma, Xfce and most others) start every entry at session start, so it takes
/// effect at the next login.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class XdgAutostartBackend : IAutostartBackend
{
    private readonly string _autostartDirectory;

    /// <param name="configHome">Overrides the XDG config home (tests use a temporary one).</param>
    public XdgAutostartBackend(string? configHome = null)
        => _autostartDirectory = Path.Combine(
            configHome ?? ResolveConfigHome(
                Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
            "autostart");

    /// <summary>The XDG base directory rule: <c>$XDG_CONFIG_HOME</c> when set to an absolute path,
    /// otherwise <c>$HOME/.config</c>.</summary>
    internal static string ResolveConfigHome(string? xdgConfigHome, string home) =>
        !string.IsNullOrEmpty(xdgConfigHome) && Path.IsPathRooted(xdgConfigHome)
            ? xdgConfigHome
            : Path.Combine(home, ".config");

    private string EntryPath(string entryName) => Path.Combine(_autostartDirectory, entryName + ".desktop");

    public void Enable(string entryName, string executablePath, IReadOnlyList<string> args, string displayName)
        => AutostartPaths.WriteFileAtomically(
            EntryPath(entryName),
            BuildDesktopEntry(string.IsNullOrWhiteSpace(displayName) ? entryName : displayName, executablePath, args));

    public void Disable(string entryName)
    {
        var path = EntryPath(entryName);
        if (File.Exists(path))
            File.Delete(path);
    }

    public bool IsEnabled(string entryName) => File.Exists(EntryPath(entryName));

    /// <summary>Builds the desktop entry.</summary>
    internal static string BuildDesktopEntry(string displayName, string executablePath, IReadOnlyList<string> args)
    {
        var sb = new StringBuilder();
        sb.Append("[Desktop Entry]\n");
        sb.Append("Type=Application\n");
        sb.Append("Name=").Append(AutostartPaths.EscapeDesktopString(displayName)).Append('\n');
        sb.Append("Exec=").Append(AutostartPaths.BuildDesktopExec(executablePath, args)).Append('\n');
        sb.Append("Terminal=false\n");
        sb.Append("X-GNOME-Autostart-enabled=true\n");
        return sb.ToString();
    }
}
