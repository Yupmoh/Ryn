using System.Globalization;
using Ryn.Core;
using Ryn.Core.Internal;

namespace Ryn.Ipc;

#pragma warning disable CA1812 // Instantiated by generated DI code
internal sealed class WindowCommands
#pragma warning restore CA1812
{
    private readonly CurrentWindowAccessor _windows;
    private readonly IRynWindowManager _manager;
    private readonly RynOptions _appOptions;

    public WindowCommands(CurrentWindowAccessor windows, IRynWindowManager manager, RynOptions appOptions)
    {
        _windows = windows;
        _manager = manager;
        _appOptions = appOptions;
    }

    [RynCommand("window.close")]
    public void Close() => _windows.Current.Close();

    [RynCommand("window.minimize")]
    public void Minimize() => _windows.Current.Minimize();

    [RynCommand("window.toggleMaximize")]
    public void ToggleMaximize() => _windows.Current.ToggleMaximize();

    /// <summary>Sets whether the current window is maximized.</summary>
    [RynCommand("window.setMaximized")]
    public void SetMaximized(bool maximized) => _windows.Current.SetMaximized(maximized);

    /// <summary>Returns whether the current window is maximized.</summary>
    [RynCommand("window.isMaximized")]
    public bool IsMaximized() => _windows.Current.IsMaximized;

    /// <summary>Programmatic window drag. For title bars, prefer the <c>data-webview-drag</c> attribute, which
    /// drags natively inside the mousedown with no IPC lag (see docs/custom-title-bars.md).</summary>
    [RynCommand("window.startDrag")]
    public void StartDrag() => _windows.Current.StartDrag();

    [RynCommand("window.startResize")]
    public void StartResize(int edge) => _windows.Current.StartResize((WindowEdge)edge);

    [RynCommand("window.setTitle")]
    public void SetTitle(string title) => _windows.Current.Title = title;

    [RynCommand("window.setSize")]
    public void SetSize(int width, int height)
    {
        _windows.Current.Width = width;
        _windows.Current.Height = height;
    }

    [RynCommand("window.setPosition")]
    public void SetPosition(int x, int y) => _windows.Current.Move(x, y);

    [RynCommand("window.setFullscreen")]
    public void SetFullscreen(bool fullscreen) => _windows.Current.SetFullscreen(fullscreen);

    [RynCommand("window.setAlwaysOnTop")]
    public void SetAlwaysOnTop(bool alwaysOnTop) => _windows.Current.SetAlwaysOnTop(alwaysOnTop);

    /// <summary>Sets main-page zoom, clamped to 0.25–5.0.</summary>
    [RynCommand("window.setPageZoom")]
    public void SetPageZoom(double factor) => _windows.Current.SetPageZoom(factor);

    /// <summary>Returns the current main-page zoom factor.</summary>
    [RynCommand("window.getPageZoom")]
    public double GetPageZoom() => _windows.Current.GetPageZoom();

    /// <summary>Makes the calling window ignore mouse input (clicks fall through to what's beneath). The page
    /// keeps running and can still invoke commands — it just gets no mouse events — so re-enabling input needs
    /// a non-mouse trigger (a timer or event in this page, C#, or another window).</summary>
    [RynCommand("window.setClickThrough")]
    public void SetClickThrough(bool clickThrough) => _windows.Current.SetClickThrough(clickThrough);

    /// <summary>
    /// Starts a native macOS window drag anchored to the retained mousedown event, verified against the
    /// verdict point (viewport-top-left CSS pixels). Invoked by the injected title-bar script when the live
    /// DOM rules a mousedown point draggable; no-op off macOS (the script uses <c>window.startDrag</c> there).
    /// </summary>
    [RynCommand("window.beginNativeDrag")]
    public void BeginNativeDrag(double x, double y) => _windows.Current.BeginNativeDrag(x, y);

    /// <summary>Positions the macOS traffic-light buttons (close button top-left, points from the window top-left).</summary>
    [RynCommand("window.setTrafficLightPosition")]
    public void SetTrafficLightPosition(double x, double y) =>
        _windows.Current.SetTrafficLightPosition(new TrafficLightPosition(x, y));

    /// <summary>Sets the window backdrop: "none", "blur", "acrylic", or "mica" (unknown values are ignored).</summary>
    [RynCommand("window.setBackdrop")]
    public void SetBackdrop(string material)
    {
        if (TryParseBackdrop(material, out var value))
            _windows.Current.SetBackdrop(value);
    }

    /// <summary>Returns the effective backdrop material as a lowercase string (may be "none" if it degraded).</summary>
    [RynCommand("window.getBackdrop")]
    public string GetBackdrop() => _windows.Current.GetBackdrop() switch
    {
        BackdropMaterial.Blur => "blur",
        BackdropMaterial.Acrylic => "acrylic",
        BackdropMaterial.Mica => "mica",
        _ => "none",
    };

    private static bool TryParseBackdrop(string material, out BackdropMaterial value)
    {
        value = BackdropMaterial.None;
        if (string.Equals(material, "none", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(material, "blur", StringComparison.OrdinalIgnoreCase)) { value = BackdropMaterial.Blur; return true; }
        if (string.Equals(material, "acrylic", StringComparison.OrdinalIgnoreCase)) { value = BackdropMaterial.Acrylic; return true; }
        if (string.Equals(material, "mica", StringComparison.OrdinalIgnoreCase)) { value = BackdropMaterial.Mica; return true; }
        return false;
    }

    [RynCommand("window.center")]
    public void Center() => _windows.Current.Center();

    /// <summary>Returns the id of the window whose page invoked this command.</summary>
    [RynCommand("window.current")]
    public int Current() => _windows.Current.Id;

    /// <summary>Returns the ids of all currently-open windows.</summary>
    [RynCommand("window.list")]
    public int[] List() => _manager.Windows.Select(w => w.Id).ToArray();

    /// <summary>
    /// Opens a new window and returns its id. Each field is an optional named argument so JS calls it naturally
    /// as <c>window.__ryn.invoke('window.open', { title, width, height, html })</c>; omitted fields fall back to
    /// the window defaults. Provide one of <paramref name="url"/>/<paramref name="html"/>/
    /// <paramref name="contentDirectory"/> for the window's content. A page-supplied
    /// <paramref name="contentDirectory"/> must lie inside the app's own content root (see
    /// <see cref="ResolvePageContentDirectory"/>).
    /// </summary>
    [RynCommand("window.open")]
    public string Open(
        string? title = null,
        int? width = null,
        int? height = null,
        int? x = null,
        int? y = null,
        bool? isMaximized = null,
        bool? resizable = null,
        bool? devTools = null,
        string? url = null,
        string? html = null,
        string? contentDirectory = null)
    {
        // OpenedByPage: a page-supplied url must not create new IPC trust (NativeAppHost.ProjectWindowOptions).
        var options = new RynWindowOptions { OpenedByPage = true };
        if (title is not null) options.Title = title;
        if (width is { } w) options.Width = w;
        if (height is { } h) options.Height = h;
        if (x is { } originX) options.X = originX;
        if (y is { } originY) options.Y = originY;
        if (isMaximized is { } maximized) options.IsMaximized = maximized;
        if (resizable is { } r) options.Resizable = r;
        if (devTools is { } d) options.DevTools = d;
        if (url is not null && Uri.TryCreate(url, UriKind.Absolute, out var parsed)) options.Url = parsed;
        if (html is not null) options.Html = html;
        if (contentDirectory is not null) options.ContentDirectory = ResolvePageContentDirectory(contentDirectory);

        return _manager.OpenWindow(options).Id.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// A window's content directory is served as the app's trusted page, with the IPC bridge and the app's full
    /// capability set, so a page may only open one over a directory inside the app's own content root
    /// (<see cref="RynOptions.ContentDirectory"/>); otherwise a compromised page could serve <c>/</c> or the home
    /// folder as trusted content. A relative path is taken from the content root. Both paths are canonicalized
    /// with symlinks resolved, so neither <c>..</c> nor a symlink can step outside the root.
    /// </summary>
    private string ResolvePageContentDirectory(string requested)
    {
        if (_appOptions.ContentDirectory is not { } configuredRoot)
            throw new UnauthorizedAccessException(
                "window.open: contentDirectory is not allowed because the app does not serve a ContentDirectory");

        var root = RynPath.Canonicalize(Path.GetFullPath(configuredRoot, AppContext.BaseDirectory));
        var resolved = RynPath.Canonicalize(Path.GetFullPath(requested, root));
        if (!RynPath.IsContainedIn(resolved, root, RynPath.HostComparison))
            throw new UnauthorizedAccessException(
                $"window.open: contentDirectory '{requested}' is outside the app's content directory");

        return resolved;
    }
}
