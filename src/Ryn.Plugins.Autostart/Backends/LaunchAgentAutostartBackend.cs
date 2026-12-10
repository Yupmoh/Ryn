using System.Runtime.Versioning;
using System.Text;

namespace Ryn.Plugins.Autostart;

/// <summary>
/// macOS launch at login through a LaunchAgent plist in <c>~/Library/LaunchAgents</c>. launchd loads every
/// agent in that directory when the user logs in and starts those with <c>RunAtLoad</c>, which works for
/// unsigned apps (no SMAppService or authorization prompt). The file is not loaded with <c>launchctl</c>:
/// registering it must not start a second copy of the app now, so it takes effect at the next login.
/// macOS 13 and later list the item under Login Items and may notify the user that it was added.
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed class LaunchAgentAutostartBackend : IAutostartBackend
{
    private readonly string _agentsDirectory;

    /// <param name="homeDirectory">Overrides the home directory (tests use a temporary one).</param>
    public LaunchAgentAutostartBackend(string? homeDirectory = null)
        => _agentsDirectory = Path.Combine(
            homeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents");

    private string PlistPath(string entryName) => Path.Combine(_agentsDirectory, entryName + ".plist");

    public void Enable(string entryName, string executablePath, IReadOnlyList<string> args, string displayName)
        => AutostartPaths.WriteFileAtomically(PlistPath(entryName), BuildPlist(entryName, executablePath, args));

    public void Disable(string entryName)
    {
        var path = PlistPath(entryName);
        if (File.Exists(path))
            File.Delete(path);
    }

    public bool IsEnabled(string entryName) => File.Exists(PlistPath(entryName));

    /// <summary>Builds the LaunchAgent property list.</summary>
    /// <exception cref="ArgumentException">A value holds a character XML 1.0 cannot represent.</exception>
    internal static string BuildPlist(string entryName, string executablePath, IReadOnlyList<string> args)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        sb.Append("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n");
        sb.Append("<plist version=\"1.0\">\n<dict>\n");
        sb.Append("\t<key>Label</key>\n\t<string>").Append(EscapeXml(entryName)).Append("</string>\n");
        sb.Append("\t<key>ProgramArguments</key>\n\t<array>\n");
        sb.Append("\t\t<string>").Append(EscapeXml(executablePath)).Append("</string>\n");
        foreach (var arg in args)
            sb.Append("\t\t<string>").Append(EscapeXml(arg)).Append("</string>\n");
        sb.Append("\t</array>\n");
        sb.Append("\t<key>RunAtLoad</key>\n\t<true/>\n");
        sb.Append("</dict>\n</plist>\n");
        return sb.ToString();
    }

    private static string EscapeXml(string value)
    {
        foreach (var rune in value.EnumerateRunes())
        {
            // XML 1.0 has no representation for C0 controls other than tab, LF and CR (not even escaped),
            // and a parser would turn a literal CR into LF.
            if ((rune.Value < 0x20 && rune.Value is not (0x09 or 0x0A)) || rune.Value is 0xFFFE or 0xFFFF)
                throw new ArgumentException($"'{value}' contains a character a property list cannot hold.", nameof(value));
        }

        return value
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);
    }
}
