using System.Buffers;
using System.Text;

namespace Ryn.Plugins.Autostart;

/// <summary>Pure helpers shared by the autostart backends: the launch path, entry names and quoting.</summary>
internal static class AutostartPaths
{
    /// <summary>
    /// The executable the entry launches: <see cref="Environment.ProcessPath"/>, which inside a macOS bundle
    /// is already <c>Foo.app/Contents/MacOS/Foo</c>. Refuses paths that would not survive until the next
    /// login: the <c>dotnet</c> host (the entry would start the host without the app) and a macOS App
    /// Translocation mount (the randomized read-only copy Gatekeeper runs quarantined downloads from).
    /// </summary>
    /// <param name="processPath">Overrides <see cref="Environment.ProcessPath"/> (tests).</param>
    /// <exception cref="InvalidOperationException">No stable executable path is available.</exception>
    internal static string ResolveExecutablePath(string? processPath = null)
    {
        var path = processPath ?? Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException("The running executable's path is unknown, so it cannot be registered to launch at login.");

        if (string.Equals(Path.GetFileNameWithoutExtension(path), "dotnet", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "The app is running under the 'dotnet' host; launch it through its own executable (apphost or published build) to register it for login.");

        if (path.Contains("/AppTranslocation/", StringComparison.Ordinal))
            throw new InvalidOperationException(
                "The app is running from a macOS App Translocation path; move it (for example to /Applications) and relaunch before enabling launch at login.");

        return path;
    }

    /// <summary>
    /// Entry names become a plist or desktop-entry file name and a registry value name, so they are limited
    /// to reverse-DNS-style characters: letters, digits, dot, hyphen and underscore, starting with a letter
    /// or digit.
    /// </summary>
    /// <exception cref="ArgumentException">The name is empty, too long, or has other characters.</exception>
    internal static void ValidateEntryName(string entryName)
    {
        ArgumentException.ThrowIfNullOrEmpty(entryName);
        if (entryName.Length > 200
            || !char.IsAsciiLetterOrDigit(entryName[0])
            || entryName.AsSpan().IndexOfAnyExcept(EntryNameChars) >= 0)
        {
            throw new ArgumentException(
                $"Autostart entry name '{entryName}' must be 1-200 characters of letters, digits, '.', '-' or '_', starting with a letter or digit.",
                nameof(entryName));
        }
    }

    private static readonly SearchValues<char> EntryNameChars =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789.-_");

    /// <summary>
    /// Builds a desktop-entry <c>Exec</c> value. Each token is quoted per the Desktop Entry Specification
    /// when it holds a reserved character (inside quotes, <c>"</c>, <c>`</c>, <c>$</c> and <c>\</c> are
    /// backslash-escaped), <c>%</c> is doubled so it is not read as a field code, and the line then gets the
    /// general string escapes (<c>\\</c>, <c>\n</c>, <c>\t</c>, <c>\r</c>), which readers undo first.
    /// </summary>
    internal static string BuildDesktopExec(string executablePath, IReadOnlyList<string> args)
    {
        var line = new StringBuilder(QuoteDesktopExecToken(executablePath));
        foreach (var arg in args)
            line.Append(' ').Append(QuoteDesktopExecToken(arg));
        return EscapeDesktopString(line.ToString());
    }

    private static string QuoteDesktopExecToken(string token)
    {
        token = token.Replace("%", "%%", StringComparison.Ordinal);
        if (token.Length > 0 && token.AsSpan().IndexOfAny(DesktopReservedChars) < 0)
            return token;

        var quoted = new StringBuilder(token.Length + 2).Append('"');
        foreach (var ch in token)
        {
            if (ch is '"' or '`' or '$' or '\\')
                quoted.Append('\\');
            quoted.Append(ch);
        }

        return quoted.Append('"').ToString();
    }

    private static readonly SearchValues<char> DesktopReservedChars = SearchValues.Create(
        " \t\n\r\"'\\><~|&;$*?#()`");

    /// <summary>Applies the desktop-entry escapes for <c>string</c> and <c>localestring</c> values.</summary>
    internal static string EscapeDesktopString(string value) => value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("\n", "\\n", StringComparison.Ordinal)
        .Replace("\t", "\\t", StringComparison.Ordinal)
        .Replace("\r", "\\r", StringComparison.Ordinal);

    /// <summary>
    /// Quotes one argument for a Windows command line per the <c>CommandLineToArgvW</c> rules (the HKCU Run
    /// value is parsed that way at login): tokens without whitespace or quotes pass through; others are
    /// wrapped in double quotes with embedded quotes escaped and the backslashes before them doubled.
    /// </summary>
    internal static string QuoteWindowsArg(string argument)
    {
        if (argument.Length > 0 && argument.AsSpan().IndexOfAny(WindowsSpecialChars) < 0)
            return argument;

        var sb = new StringBuilder(argument.Length + 2);
        sb.Append('"');
        var backslashes = 0;
        foreach (var ch in argument)
        {
            if (ch == '\\')
            {
                backslashes++;
                continue;
            }

            if (ch == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                backslashes = 0;
                sb.Append('"');
                continue;
            }

            sb.Append('\\', backslashes);
            backslashes = 0;
            sb.Append(ch);
        }

        // Backslashes before the closing quote are doubled too.
        sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    private static readonly SearchValues<char> WindowsSpecialChars = SearchValues.Create(" \t\"");

    /// <summary>The HKCU Run value: the quoted executable followed by the quoted arguments.</summary>
    internal static string BuildRunKeyValue(string executablePath, IReadOnlyList<string> args)
    {
        var sb = new StringBuilder(QuoteWindowsArg(executablePath));
        foreach (var arg in args)
            sb.Append(' ').Append(QuoteWindowsArg(arg));
        return sb.ToString();
    }

    /// <summary>
    /// Writes <paramref name="contents"/> to <paramref name="path"/> through a temporary file in the same
    /// directory and an atomic rename, so a crash never leaves a truncated entry. On Unix the file is created
    /// 0644: launchd ignores agents that are group- or world-writable.
    /// </summary>
    internal static void WriteFileAtomically(string path, string contents)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        }

        try
        {
            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(contents));
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
