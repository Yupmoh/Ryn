namespace Ryn.Plugins.Autostart;

/// <summary>Configuration for the launch-at-login (autostart) plugin.</summary>
public sealed class AutostartOptions
{
    /// <summary>
    /// The entry identity: the macOS LaunchAgent label and plist name, the Linux desktop-entry file name and
    /// the Windows Run value name. Letters, digits, '.', '-' and '_' only. Defaults to
    /// <c>RynOptions.ApplicationId</c> when the app sets one, otherwise to the entry assembly name.
    /// </summary>
    public string? EntryName { get; set; }

    /// <summary>Arguments the app is launched with at login, used by the <c>autostart.enable</c> command and
    /// by <see cref="AutostartService.Enable"/> without explicit arguments.</summary>
    public IList<string> Args { get; } = new List<string>();
}
