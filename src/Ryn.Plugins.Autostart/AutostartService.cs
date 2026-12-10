using Ryn.Core;

namespace Ryn.Plugins.Autostart;

/// <summary>
/// Launch at login from C#: enable, disable and query the app's entry. The <c>autostart.*</c> JavaScript
/// commands call the same methods. Resolve it from DI after <c>AddRynAutostart</c>.
/// </summary>
/// <remarks>
/// The entry launches <see cref="Environment.ProcessPath"/> (inside a macOS bundle that is
/// <c>Foo.app/Contents/MacOS/Foo</c>) with the configured arguments. Every platform reads it at the next
/// login: macOS a LaunchAgent, Linux an XDG autostart entry, Windows the HKCU Run value. Enabling never
/// starts the app now.
/// </remarks>
public sealed class AutostartService
{
    private readonly IAutostartBackend _backend;
    private readonly string[] _defaultArgs;
    private readonly string _displayName;
    private readonly Func<string> _resolveExecutablePath;

    internal AutostartService(
        IAutostartBackend backend,
        AutostartOptions options,
        RynOptions appOptions,
        string? entryAssemblyName,
        Func<string>? resolveExecutablePath = null)
    {
        _backend = backend;
        EntryName = options.EntryName ?? appOptions.ResolveAppUniqueId(entryAssemblyName);
        AutostartPaths.ValidateEntryName(EntryName);
        _defaultArgs = [.. options.Args];
        _displayName = appOptions.Title;
        _resolveExecutablePath = resolveExecutablePath ?? (static () => AutostartPaths.ResolveExecutablePath());
    }

    /// <summary>The entry identity: the LaunchAgent label and plist name, the desktop-entry file name, or
    /// the Run value name.</summary>
    public string EntryName { get; }

    /// <summary>Creates or replaces the entry. Calling it again rewrites the same entry.</summary>
    /// <param name="args">Arguments the app is launched with at login; <see langword="null"/> uses
    /// <see cref="AutostartOptions.Args"/>.</param>
    /// <exception cref="InvalidOperationException">The app has no stable executable path (it runs under the
    /// <c>dotnet</c> host or from a macOS App Translocation mount).</exception>
    public void Enable(IReadOnlyList<string>? args = null)
    {
        args ??= _defaultArgs;
        foreach (var arg in args)
            ArgumentNullException.ThrowIfNull(arg, nameof(args));
        _backend.Enable(EntryName, _resolveExecutablePath(), args, _displayName);
    }

    /// <summary>Removes the entry; a no-op when it does not exist.</summary>
    public void Disable() => _backend.Disable(EntryName);

    /// <summary>Whether the entry exists.</summary>
    public bool IsEnabled() => _backend.IsEnabled(EntryName);
}
