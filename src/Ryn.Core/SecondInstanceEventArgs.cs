namespace Ryn.Core;

/// <summary>
/// Data for <see cref="RynApplication.SecondInstanceLaunched"/>: what a later launch of the application
/// handed to the running instance before exiting. Delivered when single-instance coordination is enabled
/// with <see cref="RynApplicationBuilder.UseSingleInstance"/>.
/// </summary>
public sealed class SecondInstanceEventArgs : EventArgs
{
    /// <summary>Command-line arguments the later launch received, without the executable name (argv[0]).</summary>
    public required IReadOnlyList<string> Args { get; init; }

    /// <summary>Working directory the later launch started in.</summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>
    /// Whether the main window is raised and focused after the handlers return. Defaults to
    /// <see langword="true"/>; set it to <see langword="false"/> to handle the launch without bringing the
    /// app to the front (for example a tray app that only opens a document in the background).
    /// </summary>
    public bool ActivateMainWindow { get; set; } = true;
}
