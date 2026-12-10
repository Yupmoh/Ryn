using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Ryn.Core.Internal;
using Ryn.Interop;

namespace Ryn.Core;

public sealed unsafe class RynWindow : IRynWindow, IDisposable
{
    // The application host that owns the native saucer_application, the run loop, and the UI-thread
    // marshalling. Per-window operations delegate their post/quit/scheme-registration through it. Null only
    // for a standalone test instance constructed without a host (no native work is ever issued in that case).
    private readonly NativeAppHost? _host;
    private readonly RynOptions _options;
    private readonly TaskCompletionSource _closeTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private saucer_window* _window;
    private saucer_webview* _webview;
    private void* _selfHandle;

    private RynWebView? _rynWebView;
    private LocalWebServer? _localServer;
    private SystemThemeDetector? _themeDetector;
    private WindowStatePersistence? _statePersistence;

    private CommandDispatchHandler? _commandHandler;
    private WebViewNavigatingHandler? _webViewNavigatingHandler;
    private WebViewNavigatedHandler? _webViewNavigatedHandler;
    private WebViewDomReadyHandler? _webViewDomReadyHandler;
    private WebViewLoadStateChangedHandler? _webViewLoadStateChangedHandler;
    private WebViewPermissionRequestedHandler? _webViewPermissionRequestedHandler;

    private volatile string _cachedTitle;
    private int _cachedWidth;
    private int _cachedHeight;
    private volatile bool _cachedResizable;
    // Tracks native maximize/restore events plus the startup IsMaximized option, so the
    // IRynWindow.IsMaximized getter stays lock-free and thread-safe (mirrors _cachedResizable).
    private volatile bool _isMaximized;
    private int _cachedX;
    private int _cachedY;
    // Last known NON-maximized geometry, tracked separately from the live caches above so a maximized close
    // persists the size/position to restore to rather than the maximized rect (ARC-05). Seeded at init from
    // the window's initial placement and only updated while the window is not maximized.
    private int _normalX;
    private int _normalY;
    private int _normalWidth;
    private int _normalHeight;
    private double _pageZoom = 1.0;
    private volatile bool _usesPageZoomFallback;
    private nint _linuxResizeSurface;
    private nuint _linuxResizeRealizeHandler;
    private nuint _linuxResizeLayoutHandler;
    private bool _usesCompositorPlacement;
    private nuint _moveObserverRegistration;
    private volatile bool _disposed;

    /// <inheritdoc />
    public event EventHandler<WindowClosingEventArgs>? Closing;

    /// <inheritdoc />
    public event EventHandler? Closed;

    /// <summary>
    /// Raised after every <see cref="Closing"/> handler has allowed the close, while the native window and
    /// its child views are still alive. Native teardown that must precede window destruction (e.g. releasing
    /// child webviews whose saucer event listeners reference the window) belongs here, not on
    /// <see cref="Closed"/> — by <see cref="Closed"/> the closed-event listener snapshot has already been
    /// taken, so listeners freed there still get invoked (use-after-free). Not raised for a cancelled close.
    /// </summary>
    internal event EventHandler? CloseApproved;

    /// <summary>Raised on the UI thread after this window's effective main-page zoom changes.</summary>
    internal event EventHandler? PageZoomChanged;

    /// <inheritdoc />
    public event EventHandler<WindowResizedEventArgs>? Resized;

    /// <inheritdoc />
    public event EventHandler? Focused;

    /// <inheritdoc />
    public event EventHandler? Blurred;

    /// <inheritdoc />
    public event EventHandler<WindowMovedEventArgs>? Moved;

    /// <inheritdoc />
    public event EventHandler<WindowStateChangedEventArgs>? StateChanged;

    /// <inheritdoc />
    public event EventHandler<ThemeChangedEventArgs>? ThemeChanged;

    /// <inheritdoc />
    public AppTheme Theme => _themeDetector?.Current ?? SystemThemeDetector.Detect();

    // Key under which this window's geometry is persisted (when PersistWindowState is enabled). The main window
    // uses the application id (legacy key); secondary windows use a per-id key to avoid corrupting each other.
    private readonly string _stateKey;

    /// <summary>Constructs a standalone window with no application host. Native operations are inert; used by
    /// tests that exercise the managed surface (events, accessor wiring) without a running event loop.</summary>
    internal RynWindow(RynOptions options) : this(host: null, id: 0, options, options.AppUniqueId, isMain: true) { }

    // Whether this is the first (main) window. The main window is created during saucer's launch (OnReady) and
    // loads its content before being shown; a secondary window is created after the loop is running and is shown
    // before its content loads (see InitializeNative). Also gates the per-window PersistWindowState key.
    private readonly bool _isMain;

    internal RynWindow(NativeAppHost? host, int id, RynOptions options, string stateKey, bool isMain)
    {
        _host = host;
        Id = id;
        _options = options;
        _stateKey = stateKey;
        _isMain = isMain;
        _cachedTitle = options.Title;
        _cachedWidth = options.Width;
        _cachedHeight = options.Height;
        _cachedResizable = options.Resizable;
        _isMaximized = options.IsMaximized == true;
    }

    /// <summary>Stable per-application window identifier, assigned by the host when the window is created.</summary>
    public int Id { get; }

    internal void SetCommandHandler(CommandDispatchHandler handler) => _commandHandler = handler;
    internal void SetWebViewNavigatingHandler(WebViewNavigatingHandler handler) => _webViewNavigatingHandler = handler;
    internal void SetWebViewNavigatedHandler(WebViewNavigatedHandler handler) => _webViewNavigatedHandler = handler;
    internal void SetWebViewDomReadyHandler(WebViewDomReadyHandler handler) => _webViewDomReadyHandler = handler;
    internal void SetWebViewLoadStateChangedHandler(WebViewLoadStateChangedHandler handler) => _webViewLoadStateChangedHandler = handler;
    internal void SetWebViewPermissionRequestedHandler(WebViewPermissionRequestedHandler handler) => _webViewPermissionRequestedHandler = handler;

    /// <summary>Completes the window's close signal so <see cref="WaitForCloseAsync"/> awaiters unblock. Used
    /// by the host's OnFinish/startup-failure paths to defensively release a still-open waiter.</summary>
    internal void CompleteCloseSignal() => _closeTcs.TrySetResult();

    public IRynWebView WebView => _rynWebView ?? throw new InvalidOperationException("Window not initialized");

    public string Title
    {
        get => _cachedTitle;
        set
        {
            _cachedTitle = value;
            RunOnUi(() =>
            {
                if (_window == null) return;
                Span<byte> buf = stackalloc byte[256];
                var str = Utf8String.Create(value, buf);
                Saucer.saucer_window_set_title(_window, str.Pointer);
                str.Dispose();
            });
        }
    }

    public int Width
    {
        get => _cachedWidth;
        set
        {
            _cachedWidth = value;
            RunOnUi(() => { if (_window != null) Saucer.saucer_window_set_size(_window, value, _cachedHeight); });
        }
    }

    public int Height
    {
        get => _cachedHeight;
        set
        {
            _cachedHeight = value;
            RunOnUi(() => { if (_window != null) Saucer.saucer_window_set_size(_window, _cachedWidth, value); });
        }
    }

    public bool Resizable
    {
        get => _cachedResizable;
        set
        {
            _cachedResizable = value;
            RunOnUi(() => { if (_window != null) Saucer.saucer_window_set_resizable(_window, (byte)(value ? 1 : 0)); });
        }
    }

    public ValueTask ShowAsync(CancellationToken cancellationToken = default)
        => new(RunOnUiAsync(() => { if (_window != null) Saucer.saucer_window_show(_window); }));

    public ValueTask HideAsync(CancellationToken cancellationToken = default)
        => new(RunOnUiAsync(() => { if (_window != null) Saucer.saucer_window_hide(_window); }));

    public ValueTask CloseAsync(CancellationToken cancellationToken = default)
        => new(RunOnUiAsync(() => { if (_window != null) Saucer.saucer_window_close(_window); }));

    public ValueTask WaitForCloseAsync(CancellationToken cancellationToken = default)
    {
        // Per-waiter cancellation: WaitAsync hangs the linked registration off a wrapper task, so cancelling
        // one caller's token never poisons the shared _closeTcs (ARC-07). Concurrent waiters — and any later
        // default-token wait — stay tied to the real close signal that OnFinish/OnWindowClosed completes.
        return cancellationToken.CanBeCanceled
            ? new ValueTask(_closeTcs.Task.WaitAsync(cancellationToken))
            : new ValueTask(_closeTcs.Task);
    }

    public ValueTask NavigateAsync(Uri url, CancellationToken cancellationToken = default) =>
        _rynWebView?.NavigateAsync(url, cancellationToken) ?? ValueTask.CompletedTask;

    /// <inheritdoc />
    public void AuthorizeIpcOrigin(string origin)
    {
        if (_localServer is null) return;
        _localServer.AuthorizeIpcOrigin(origin);
        RunOnUi(() => _rynWebView?.SetAllowedOrigins([LocalWebServer.NormalizeOrigin(origin)!]));
    }

    /// <inheritdoc />
    public void RevokeIpcOrigin(string origin)
    {
        if (_localServer is null) return;
        _localServer.RevokeIpcOrigin(origin);
        RunOnUi(() => _rynWebView?.RevokeIpcOrigin(LocalWebServer.NormalizeOrigin(origin)!));
    }

    public ValueTask<string> EvaluateJavaScriptAsync(string script, CancellationToken cancellationToken = default) =>
        _rynWebView?.EvaluateJavaScriptAsync(script, cancellationToken) ?? new ValueTask<string>(string.Empty);

    public void Close() => RunOnUi(() => { if (_window != null) Saucer.saucer_window_close(_window); });

    /// <inheritdoc />
    public void Activate() => RunOnUi(() =>
    {
        if (_window == null) return;
        // A hidden window (e.g. a tray app's) is shown and an iconified one restored; focus alone does
        // neither on every platform.
        if (Saucer.saucer_window_visible(_window) == 0)
            Saucer.saucer_window_show(_window);
        if (Saucer.saucer_window_minimized(_window) != 0)
            Saucer.saucer_window_set_minimized(_window, 0);
        Saucer.saucer_window_focus(_window);
        // saucer orders the window front but does not activate the process (see RefitWebView), so a
        // terminal-launched binary would otherwise stay behind the active app.
        if (OperatingSystem.IsMacOS()) MacOsAppActivation.Activate();
    });

    /// <summary>
    /// Requests an orderly close from any thread, used by the graceful-shutdown hook
    /// (<see cref="IRynApplicationLifetime.RequestShutdown"/> / <see cref="RynApplication.RequestShutdown"/>).
    /// Routes through <see cref="PostToUi"/> so it runs on the UI thread (queued if the loop is not up yet):
    /// closing the window fires the native CLOSE/CLOSED path, which quits the saucer loop so
    /// <see cref="RynApplication.RunAsync"/> returns and the normal disposal chain runs. A no-op after disposal.
    /// Falls back to quitting the application directly if the window handle is already gone but the app is still
    /// live, so a shutdown request is never silently dropped.
    /// </summary>
    internal void RequestClose() => PostToUi(() =>
    {
        if (_window != null) Saucer.saucer_window_close(_window);
        else _host?.Quit();
    });

    /// <summary>Closes the native window. Must be called on the UI thread (used by host-driven shutdown). A
    /// no-op before the native window exists.</summary>
    internal void CloseNativeWindow()
    {
        if (_window != null) Saucer.saucer_window_close(_window);
    }

    public void Minimize() => RunOnUi(() => { if (_window != null) Saucer.saucer_window_set_minimized(_window, 1); });

    public void ToggleMaximize() => RunOnUi(() =>
    {
        if (_window != null)
        {
            var isMax = Saucer.saucer_window_maximized(_window) != 0;
            Saucer.saucer_window_set_maximized(_window, (byte)(isMax ? 0 : 1));
        }
    });

    /// <inheritdoc />
    public void SetMaximized(bool maximized) => RunOnUi(() =>
    {
        // Direct native set: the target state is explicit, so no cached-state read is involved.
        // The MAXIMIZE/RESTORE event keeps the _isMaximized mirror in sync (same as ToggleMaximize).
        if (_window != null) Saucer.saucer_window_set_maximized(_window, (byte)(maximized ? 1 : 0));
    });

    public void Move(int x, int y) => RunOnUi(() =>
    {
        if (_window == null || _usesCompositorPlacement) return;
        Saucer.saucer_window_set_position(_window, x, y);
        HandleNativeMove();
    });

    public void SetFullscreen(bool fullscreen) =>
        RunOnUi(() => { if (_window != null) Saucer.saucer_window_set_fullscreen(_window, (byte)(fullscreen ? 1 : 0)); });

    public void SetAlwaysOnTop(bool alwaysOnTop) =>
        RunOnUi(() => { if (_window != null) Saucer.saucer_window_set_always_on_top(_window, (byte)(alwaysOnTop ? 1 : 0)); });

    public void SetPageZoom(double factor)
    {
        var clamped = WebViewPageZoom.Clamp(factor);
        Volatile.Write(ref _pageZoom, clamped);
        RunOnUi(() =>
        {
            ApplyPageZoomOnUi(clamped);
            PageZoomChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    public double GetPageZoom() => Volatile.Read(ref _pageZoom);

    /// <summary>
    /// The factor that converts this window's page CSS pixels into native points/pixels for coordinate
    /// bridges (title-bar regions, pane bounds). Equal to the page zoom under native engine zoom. Under the
    /// CSS-zoom fallback on Windows/Linux the engines implement standardized zoom — getBoundingClientRect()
    /// already returns visually scaled values — so the bridge scale is 1.0 there (scaling again would
    /// double-apply). macOS WKWebView implements CSS zoom in legacy mode (unscaled rects), so the fallback
    /// still scales — the same as the native path.
    /// </summary>
    internal double EffectiveCoordinateScale =>
        _usesPageZoomFallback && !OperatingSystem.IsMacOS() ? 1.0 : GetPageZoom();

    private void ApplyPageZoomOnUi(double factor)
    {
        if (_webview == null) return;
        _usesPageZoomFallback = !WebViewPageZoom.TryApply(_webview, factor);
        if (!_usesPageZoomFallback) return;

        var zoom = factor.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Span<byte> buffer = stackalloc byte[256];
        var script = Utf8String.Create($"document.documentElement.style.zoom={zoom};", buffer);
        Saucer.saucer_webview_execute(_webview, script.Pointer);
        script.Dispose();
    }

    public void SetClickThrough(bool clickThrough) =>
        RunOnUi(() => { if (_window != null) Saucer.saucer_window_set_click_through(_window, (byte)(clickThrough ? 1 : 0)); });

    private BackdropMaterial _effectiveBackdrop = BackdropMaterial.None;

    public void SetBackdrop(BackdropMaterial material) => RunOnUi(() =>
    {
        if (_window == null) return;
        if (material != BackdropMaterial.None)
        {
            // The material renders behind a transparent webview background, so clear it (and restore on None).
            Saucer.saucer_window_set_background(_window, 0, 0, 0, 0);
            Saucer.saucer_webview_set_background(_webview, 0, 0, 0, 0);
        }
        _effectiveBackdrop = WindowBackdrop.Apply(GetNativeWindowHandle(), material);
    });

    public BackdropMaterial GetBackdrop() => _effectiveBackdrop;

    public void Center() => RunOnUi(() =>
    {
        if (_window == null || _usesCompositorPlacement) return;
        if (!TryComputeCenter(out var x, out var y)) return;
        Saucer.saucer_window_set_position(_window, x, y);
        HandleNativeMove();
    });

    /// <summary>Reads and publishes the actual native position after a platform or programmatic move.</summary>
    internal void HandleNativeMove()
    {
        if (_window == null || _usesCompositorPlacement) return;
        int x, y;
        Saucer.saucer_window_position(_window, &x, &y);
        UpdatePosition(x, y, Saucer.saucer_window_maximized(_window) == 0);
    }

    internal bool UpdatePosition(int x, int y, bool isWindowed)
    {
        if (!isWindowed)
            return false;

        var changed = _cachedX != x || _cachedY != y;
        _cachedX = x;
        _cachedY = y;
        _normalX = x;
        _normalY = y;
        if (!changed) return false;
        Moved?.Invoke(this, new WindowMovedEventArgs { X = x, Y = y });
        _rynWebView?.EmitEvent("window.moved", $"{{\"x\":{x},\"y\":{y}}}");
        SaveTrackedWindowState();
        return true;
    }

    public void StartDrag() => RunOnUi(() =>
    {
        if (_window == null) return;
        if (OperatingSystem.IsWindows())
        {
            WindowsWindowDrag.Start(GetNativeWindowHandle());
            return;
        }
        Saucer.saucer_window_start_drag(_window);
    });

    public void StartResize(WindowEdge edge) => RunOnUi(() =>
    {
        if (_window == null) return;
        if (OperatingSystem.IsLinux())
        {
            // saucer's GTK start_resize re-posts itself forever instead of reaching GDK; start it directly.
            if (_cachedResizable)
                LinuxWindowResize.Start(GetNativeWindowHandle(), edge);
            return;
        }
        Saucer.saucer_window_start_resize(_window, (saucer_window_edge)edge);
    });

    /// <summary>
    /// Marshals a native window operation onto saucer's UI thread via the application host. Native
    /// window/AppKit calls are not thread-safe, so mutating operations are posted to the application loop
    /// (a no-op deferral when already on the UI thread). Safe to call from any thread; inert without a host.
    /// </summary>
    /// <inheritdoc />
    public bool IsMaximized => _isMaximized;

    private void RunOnUi(Action action)
    {
        if (_disposed)
            return;
        _host?.RunOnUi(action);
    }

    /// <summary>
    /// Like <see cref="RunOnUi"/> but returns a Task that completes when the posted action has actually run
    /// on the UI thread (or faults if it throws) — so Show/Hide/CloseAsync genuinely await execution rather
    /// than returning a completed task immediately. Completes immediately if the loop isn't running.
    /// </summary>
    private Task RunOnUiAsync(Action action)
    {
        if (_disposed || _host is not { IsRunning: true })
            return Task.CompletedTask;

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RunOnUi(() =>
        {
            try { action(); tcs.TrySetResult(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { tcs.TrySetException(ex); }
        });
        return tcs.Task;
    }

    /// <summary>
    /// Runs <paramref name="action"/> on the UI thread, used by <see cref="IMainThreadDispatcher"/> to fence
    /// native UI calls (tray/audio AppKit work) made from worker threads (Cluster C / INT-02). Delegates to the
    /// host, which runs inline when already on the UI thread, queues it when the native app is not up yet, or
    /// posts via saucer otherwise. Safe to call from any thread. A no-op after disposal or without a host.
    /// </summary>
    internal void PostToUi(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (_disposed)
            return;
        _host?.PostToUi(action);
    }

    /// <summary>
    /// Like <see cref="PostToUi"/> but returns a Task that completes when the action has run on the UI thread
    /// (or faults if it throws). Used by <see cref="IMainThreadDispatcher.InvokeAsync"/>. Completes without
    /// running if the window has been disposed or has no host.
    /// </summary>
    internal Task InvokeOnUiAsync(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (_disposed)
            return Task.CompletedTask;
        return _host?.InvokeOnUiAsync(action) ?? Task.CompletedTask;
    }

    /// <summary>
    /// Creates the native window and webview, applies options, wires events and content, and shows the window.
    /// Called by the host on the UI thread (inside OnReady) after the application exists. Throws on a native
    /// creation failure; the host's OnReady catch quits the loop and surfaces the exception.
    /// </summary>
    internal void InitializeNative()
    {
        var app = _host!.App;
        // Allocate the per-window GCHandle that backs this window's native event callbacks (CLOSE/CLOSED/…),
        // freed in DisposeNative. The host owns a separate handle for the app-level OnReady/OnFinish callbacks.
        _selfHandle = NativeCallbackHelper.Alloc(this);
        int error = 0;
        _window = Saucer.saucer_window_new(app, &error);
        if (_window == null) throw new InvalidOperationException($"Failed to create saucer window (error code: {error})");
        _usesCompositorPlacement = LinuxDisplay.IsNativeWayland();
        // Schemes are registered with the engine process-globally and must exist before the webview is created
        // (saucer silently no-ops handle_scheme for a scheme it wasn't told about pre-creation). The host
        // dedupes, so the reserved "ryn" scheme and any scheme shared across windows are registered once.
        _host.RegisterScheme("ryn");
        foreach (var customScheme in _options.CustomSchemes)
        {
            if (!string.Equals(customScheme, "ryn", StringComparison.OrdinalIgnoreCase))
                _host.RegisterScheme(customScheme);
        }
        var webviewOpts = Saucer.saucer_webview_options_new(_window);
        // GPU acceleration and engine flags must be set on the options before the webview is created — they
        // configure how the render process is spun up, so there is no after-the-fact equivalent on a live webview.
        Saucer.saucer_webview_options_set_hardware_acceleration(webviewOpts, _options.HardwareAcceleration ? (byte)1 : (byte)0);
        // Ryn's injected title-bar script owns the data-webview-* contract for every non-Native style. saucer's
        // built-in attribute script handles the same attributes on mousedown with its own value grammar, so leaving
        // it enabled makes one press act twice (a maximize button toggles back, resize edges disagree).
        if (_options.TitleBarStyle is not TitleBarStyle.Native)
            Saucer.saucer_webview_options_set_attributes(webviewOpts, 0);
        if (_options.BrowserFlags.Count > 0)
        {
            Span<byte> flagBuf = stackalloc byte[256];
            foreach (var flag in _options.BrowserFlags)
            {
                if (string.IsNullOrEmpty(flag)) continue;
                var flagStr = Utf8String.Create(flag, flagBuf);
                Saucer.saucer_webview_options_append_browser_flag(webviewOpts, flagStr.Pointer);
                flagStr.Dispose();
            }
        }
        _webview = Saucer.saucer_webview_new(webviewOpts, &error);
        Saucer.saucer_webview_options_free(webviewOpts);
        if (_webview == null) throw new InvalidOperationException($"Failed to create saucer webview (error code: {error})");
        ApplyWindowOptions();
        int ix, iy;
        Saucer.saucer_window_position(_window, &ix, &iy);
        _cachedX = ix;
        _cachedY = iy;
        _normalX = ix;
        _normalY = iy;
        _normalWidth = _cachedWidth;
        _normalHeight = _cachedHeight;
        _rynWebView = new RynWebView(_webview, app, _options.IpcCommandTimeout, _host);
        // Stamp the webview with its owning window so an IPC command dispatched from this window's page routes
        // window.* operations back to THIS window (via the ambient CurrentWindow set in ExecuteCommandAsync).
        _rynWebView.SetOwningWindow(this);
        // Tell the webview which schemes were registered with the engine above, so RegisterCustomScheme can
        // attach handlers for them (and reject "ryn"/undeclared schemes). Mirrors the pre-creation loop.
        _rynWebView.SetDeclaredSchemes(_options.CustomSchemes);
        foreach (var customScheme in _options.CustomSchemeHandlers)
            _rynWebView.RegisterCustomScheme(customScheme.Scheme, customScheme.Handler);
        if (_commandHandler is not null) _rynWebView.SetCommandHandler(_commandHandler);
        if (_webViewNavigatingHandler is not null) _rynWebView.SetWebViewNavigatingHandler(_webViewNavigatingHandler);
        if (_webViewNavigatedHandler is not null) _rynWebView.SetWebViewNavigatedHandler(_webViewNavigatedHandler);
        if (_webViewDomReadyHandler is not null) _rynWebView.SetWebViewDomReadyHandler(_webViewDomReadyHandler);
        if (_webViewLoadStateChangedHandler is not null) _rynWebView.SetWebViewLoadStateChangedHandler(_webViewLoadStateChangedHandler);
        if (_webViewPermissionRequestedHandler is not null) _rynWebView.SetWebViewPermissionRequestedHandler(_webViewPermissionRequestedHandler);
        if (_options.AllowedOrigins.Count > 0) _rynWebView.SetAllowedOrigins(_options.AllowedOrigins.ToList());
        else if (ImplicitUrlIpcOrigin(_options) is { } urlOrigin) _rynWebView.SetAllowedOrigins([urlOrigin]);
        if (_options.DevTools) _rynWebView.InjectConsoleForwardScript();
        _rynWebView.InjectFileDropScript();
        if (_options.TitleBarStyle is TitleBarStyle.Hidden or TitleBarStyle.Overlay) InjectTitleBarInsets();
        // The data-webview-* drag/control contract is meaningful for any style where the app draws its own
        // title-bar chrome (Overlay/Hidden/Frameless), not the platform-native bar.
        if (_options.TitleBarStyle is not TitleBarStyle.Native)
            _rynWebView.InjectTitleBarScript(_options.TitleBarAutoDragHeight);
        if (GetPageZoom() != 1.0) ApplyPageZoomOnUi(GetPageZoom());

        _themeDetector = new SystemThemeDetector();
        _themeDetector.ThemeChanged += t =>
            ThemeChanged?.Invoke(this, new ThemeChangedEventArgs { Theme = t });
        // Poll at the detector's default cadence (SystemThemeDetector.DefaultPollInterval, ~5s). Theme changes
        // are rare and user-initiated, so the leisurely interval keeps the per-tick child-process probe off the
        // hot path while still feeling responsive (PAP-11/ARC-18).
        _themeDetector.StartPolling();

        if (_options.PersistWindowState)
        {
            // Best-effort: a read-only/forbidden profile dir must degrade to no-persist, not abort startup at
            // the native boundary (PAP-09). WindowStatePersistence is itself disk-free at construction and
            // best-effort on Load/Save; this guard is belt-and-suspenders should that ever change.
            try
            {
                _statePersistence = new WindowStatePersistence(_stateKey);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                _statePersistence = null;
            }

            var state = _statePersistence?.Load();
            if (state is not null)
            {
                Saucer.saucer_window_set_size(_window, state.Width, state.Height);
                _cachedWidth = state.Width;
                _cachedHeight = state.Height;
                _normalWidth = state.Width;
                _normalHeight = state.Height;
                // Native Wayland owns global placement and does not expose screen coordinates. Restore only
                // compositor-independent state there; X11/XWayland and other platforms keep coordinate restore.
                if (!_usesCompositorPlacement && state.X is { } savedX && state.Y is { } savedY)
                {
                    var (clampedX, clampedY) = ClampToScreen(savedX, savedY, state.Width, state.Height);
                    Saucer.saucer_window_set_position(_window, clampedX, clampedY);
                    _cachedX = clampedX;
                    _cachedY = clampedY;
                    _normalX = clampedX;
                    _normalY = clampedY;
                }
                if (state.IsMaximized)
                    Saucer.saucer_window_set_maximized(_window, 1);
            }
            else
            {
                ApplyInitialPlacement();
            }
        }
        else
        {
            ApplyInitialPlacement();
        }

        // Sync the cache with the native window now that initial placement and persisted-state restoration have
        // settled — either path can leave the window maximized without a MAXIMIZE event reaching us. Reading the
        // native state here gives the subscription below a correct baseline.
        _isMaximized = Saucer.saucer_window_maximized(_window) != 0;
        SubscribeWindowEvents();
        _moveObserverRegistration = WindowMoveObserver.Install(GetNativeWindowHandle(), _selfHandle, _usesCompositorPlacement);
        // The main window is created during AppKit's launch display cycle and loads before it is shown. A
        // secondary window is created after the loop is already running: show it FIRST, then load on the next
        // tick so the window is on screen when its content navigates. NOTE: on macOS a WKWebView created after
        // launch may still not composite its content — a WebKit limitation with windows opened off the launch
        // cycle (see docs/multi-window.md). Showing-then-loading at least paints the page's themed background
        // instead of a blank white view.
        if (_isMain)
        {
            LoadContent();
            Saucer.saucer_window_show(_window);
            _host?.RunOnUi(RefitWebView);
        }
        else
        {
            Saucer.saucer_window_show(_window);
            _host?.RunOnUi(() =>
            {
                if (_disposed || _webview == null) return;
                RefitWebView();
                LoadContent();
            });
        }
    }

    /// <summary>True when this window's webview trusts <paramref name="origin"/> for IPC. UI thread.</summary>
    internal bool TrustsIpcOrigin(string origin) => _rynWebView?.TrustsIpcOrigin(origin) == true;

    /// <summary>
    /// The origin a window's <see cref="RynOptions.Url"/> implicitly trusts for IPC when no explicit
    /// <see cref="RynOptions.AllowedOrigins"/> are set, or null when the URL's origin is not trusted
    /// (<see cref="RynOptions.TrustUrlOrigin"/>).
    /// </summary>
    internal static string? ImplicitUrlIpcOrigin(RynOptions options) =>
        options.AllowedOrigins.Count == 0 && options.Url is { } url && options.TrustUrlOrigin
            ? url.GetLeftPart(UriPartial.Authority)
            : null;

    /// <summary>True when the window's URL is a trusted loopback dev server that gets an IPC-only Ryn server.</summary>
    internal static bool StartsIpcOnlyServer(RynOptions options) =>
        options.Url is { } url
        && options.TrustUrlOrigin
        && url.Scheme == Uri.UriSchemeHttp
        && (url.IsLoopback || url.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Navigates the webview to the window's configured content: an external dev/remote URL, a local-server
    /// origin, a content directory, or inline HTML (over the ryn:// app scheme where applicable). Split out of
    /// <see cref="InitializeNative"/> so a secondary window can defer the load until after it is shown.
    /// </summary>
    private void LoadContent()
    {
        if (_rynWebView == null || _webview == null)
            return;

        // Cross-origin isolation (COOP/COEP/CORP) applies to ryn:// scheme content; the local-server path passes
        // it through its constructor below. Harmless on the dev-server/remote paths (they don't serve via ryn://).
        _rynWebView.SetCrossOriginIsolation(_options.CrossOriginIsolation);

        if (_options.Url != null)
        {
            var url = _options.Url;

            if (StartsIpcOnlyServer(_options))
            {
                // Dev-server (e.g. Vite) workflow: the UI is served by an external loopback dev server, so a
                // relative /ipc POST would hit the dev server (404) and IPC would silently break. Start an
                // IPC-only Ryn server and point the bridge at it (absolute URL) with CORS for the dev origin.
                var devOrigin = url.GetLeftPart(UriPartial.Authority);
                _localServer = new LocalWebServer(contentDirectory: null, _options.LocalServerPort, allowedCorsOrigin: devOrigin, maxBodyBytes: _options.MaxRequestBodyBytes);
                _localServer.StartAsync().GetAwaiter().GetResult();
                _localServer.SetWebView(_rynWebView);
                var ipcBase = _localServer.Url.TrimEnd('/');
                _rynWebView.SetAllowedOrigins([devOrigin, ipcBase]);
                _rynWebView.SetIpcBaseOverride(ipcBase);
            }
            else
            {
                // Remote content (e.g. your HTTPS website), or a URL a page opened whose origin the app does not
                // trust. IPC via window.__ryn.invoke is not wired; warn the developer rather than failing silently.
                _rynWebView.WarnInPageConsole(
                    "Ryn: window.__ryn.invoke (IPC) is only available for local content, loopback dev URLs and origins the app trusts.");
            }

            Span<byte> urlBuf = stackalloc byte[256];
            var urlStr = Utf8String.Create(url.AbsoluteUri, urlBuf);
            Saucer.saucer_webview_set_url_str(_webview, urlStr.Pointer);
            urlStr.Dispose();
        }
        else if (_options.UseLocalServer && (_options.ContentDirectory != null || _options.EmbeddedContent != null))
        {
            // Local HTTP server: a real http://localhost origin (some scripts — e.g. Cloudflare Turnstile —
            // reject the ryn:// origin). Composes both content sources: it serves embedded content from memory
            // when bundled and falls back to the content directory on disk in dev.
            _localServer = new LocalWebServer(_options.ContentDirectory, _options.LocalServerPort, crossOriginIsolation: _options.CrossOriginIsolation, maxBodyBytes: _options.MaxRequestBodyBytes);
            if (_options.EmbeddedContent != null) _localServer.SetEmbeddedContent(_options.EmbeddedContent);
            _localServer.StartAsync().GetAwaiter().GetResult();
            _localServer.SetWebView(_rynWebView);
            var serverUrl = _localServer.Url;
            _rynWebView.SetAllowedOrigins([serverUrl.TrimEnd('/')]);
            Span<byte> urlBuf = stackalloc byte[256];
            var urlStr = Utf8String.Create(serverUrl, urlBuf);
            Saucer.saucer_webview_set_url_str(_webview, urlStr.Pointer);
            urlStr.Dispose();
        }
        else if (_options.ContentDirectory != null || _options.EmbeddedContent != null)
        {
            // ryn:// scheme. Set both sources when present; the handler serves embedded content from memory first
            // and falls back to the on-disk content directory (dev mode).
            if (_options.ContentDirectory != null) _rynWebView.SetContentDirectory(_options.ContentDirectory);
            if (_options.EmbeddedContent != null) _rynWebView.SetEmbeddedContent(_options.EmbeddedContent);
            _rynWebView.NavigateToAppScheme();
        }
        else if (_options.Html != null) { _rynWebView.SetHtmlContent(_options.Html); _rynWebView.NavigateToAppScheme(); }
    }

    /// <summary>
    /// Reloads the window's page in place, re-running the current navigation (scheme handler, local
    /// server, or dev-server URL) so freshly-written content is picked up. Used only by the dev-only
    /// reload channel (see <see cref="Internal.DevReloadListener"/>); not part of the public API.
    /// Must run on the UI thread (posted via <see cref="Internal.NativeAppHost.RunOnUi"/>).
    /// </summary>
    internal void ReloadContent()
    {
        if (_disposed || _webview == null) return;
        Saucer.saucer_webview_reload(_webview);
    }

    /// <summary>
    /// Posted to run after a window has been realized: re-fits the webview to fill the window's content view,
    /// makes a newly opened window key, and — on macOS — foregrounds the app. A webview created while the event
    /// loop is already running (a secondary window opened via OpenWindow) is added before the content view is at
    /// its final size, so without the re-fit it can render at stale bounds.
    /// </summary>
    private void RefitWebView()
    {
        if (_disposed || _webview == null) return;
        Saucer.saucer_webview_reset_bounds(_webview);
        // A newly opened window should be key/front; for the main window this just reasserts the focus it holds.
        if (_window != null) Saucer.saucer_window_focus(_window);
        // Foreground the app: saucer orders the window front but does not activate the process, and a
        // terminal-launched (non-bundled) binary does not activate itself, so it would otherwise stay inactive.
        if (OperatingSystem.IsMacOS()) MacOsAppActivation.Activate();
    }

    private void ApplyWindowOptions()
    {
        // Read the caches, not _options: a setter called before native readiness (e.g. window.Title = "X")
        // updates only the cache via RunOnUi's dropped post, so applying _options here would discard it. The
        // caches are seeded from _options in the ctor, so a window with no pre-ready edits is unaffected (ARC-17).
        Span<byte> buf = stackalloc byte[256];
        var titleStr = Utf8String.Create(_cachedTitle, buf);
        Saucer.saucer_window_set_title(_window, titleStr.Pointer);
        titleStr.Dispose();
        Saucer.saucer_window_set_size(_window, _cachedWidth, _cachedHeight);
        Saucer.saucer_window_set_resizable(_window, (byte)(_cachedResizable ? 1 : 0));
        // Native min/max size constraints: the OS clamps user resizing, so the window can't be dragged past them
        // (no Resized-event workaround needed). 0 means unconstrained; only set a bound when one was requested.
        if (_options.MinWidth > 0 || _options.MinHeight > 0)
            Saucer.saucer_window_set_min_size(_window, _options.MinWidth, _options.MinHeight);
        if (_options.MaxWidth > 0 || _options.MaxHeight > 0)
            Saucer.saucer_window_set_max_size(_window, _options.MaxWidth, _options.MaxHeight);
        if (_options.Transparent || _options.Backdrop != BackdropMaterial.None)
        {
            // Fully transparent window + webview backgrounds so the page's own (semi-)transparent content
            // — or the backdrop material behind it — shows through instead of the opaque default chrome (ARC-04).
            Saucer.saucer_window_set_background(_window, 0, 0, 0, 0);
            Saucer.saucer_webview_set_background(_webview, 0, 0, 0, 0);
        }
        if (_options.Backdrop != BackdropMaterial.None)
            _effectiveBackdrop = WindowBackdrop.Apply(GetNativeWindowHandle(), _options.Backdrop);
        if (_options.ClickThrough)
            Saucer.saucer_window_set_click_through(_window, 1);
        switch (_options.TitleBarStyle)
        {
            case TitleBarStyle.Hidden:
                if (OperatingSystem.IsMacOS()) ApplyMacOsTitleBar(overlay: false);
                else Saucer.saucer_window_set_decorations(_window, saucer_window_decoration.SAUCER_WINDOW_DECORATION_PARTIAL);
                break;
            case TitleBarStyle.Overlay:
                if (OperatingSystem.IsMacOS()) ApplyMacOsTitleBar(overlay: true);
                else Saucer.saucer_window_set_decorations(_window, saucer_window_decoration.SAUCER_WINDOW_DECORATION_PARTIAL);
                break;
            case TitleBarStyle.Frameless:
                Saucer.saucer_window_set_decorations(_window, saucer_window_decoration.SAUCER_WINDOW_DECORATION_NONE);
                break;
        }
        // DOM-verdict native dragging: observe mousedown/up in sendEvent so a page verdict (BeginNativeDrag)
        // can start the drag from the REAL originating event. Passive without a verdict; any non-native style.
        if (OperatingSystem.IsMacOS() && _options.TitleBarStyle is not TitleBarStyle.Native)
        {
            var dragHandle = GetNativeWindowHandle();
            if (dragHandle != 0) MacOsTitleBar.InstallDragMonitor(dragHandle);
        }
        if (OperatingSystem.IsMacOS() && _options.TrafficLightPosition is { } tlp)
            ApplyMacOsTrafficLight(tlp.X, tlp.Y);
        if (_options.IconPath is not null && File.Exists(_options.IconPath))
        {
            Span<byte> iconBuf = stackalloc byte[1024];
            var iconStr = Utf8String.Create(_options.IconPath, iconBuf);
            int iconError;
            System.Runtime.CompilerServices.Unsafe.SkipInit(out iconError);
            var icon = Saucer.saucer_icon_new_from_file(iconStr.Pointer, &iconError);
            iconStr.Dispose();
            if (icon != null && iconError == 0) { Saucer.saucer_window_set_icon(_window, icon); Saucer.saucer_icon_free(icon); }
        }
        else
        {
            ApplyDefaultIcon();
        }
        if (_options.DevTools) { Saucer.saucer_webview_set_dev_tools(_webview, 1); Saucer.saucer_webview_set_context_menu(_webview, 1); }
    }

    /// <summary>
    /// Applies create-time origin / maximize from <see cref="RynOptions"/> after the HWND exists and
    /// before <c>saucer_window_show</c>, so the first paint is already at the saved/centered position.
    /// Unset X/Y keep saucer's default (typically centered). Persist restore still overrides this later.
    /// </summary>
    private void ApplyInitialPlacement()
    {
        if (!_usesCompositorPlacement && (_options.IsSet(nameof(RynOptions.X)) || _options.IsSet(nameof(RynOptions.Y))))
        {
            int currentX, currentY;
            Saucer.saucer_window_position(_window, &currentX, &currentY);
            var x = _options.IsSet(nameof(RynOptions.X)) ? _options.X : currentX;
            var y = _options.IsSet(nameof(RynOptions.Y)) ? _options.Y : currentY;
            var (clampedX, clampedY) = ClampToScreen(x, y, _cachedWidth, _cachedHeight);
            Saucer.saucer_window_set_position(_window, clampedX, clampedY);
            _cachedX = clampedX;
            _cachedY = clampedY;
            _normalX = clampedX;
            _normalY = clampedY;
        }

        if (_options.IsSet(nameof(RynOptions.IsMaximized)) && _options.IsMaximized)
            Saucer.saucer_window_set_maximized(_window, 1);
    }

    private static byte[]? _defaultIconBytes;
    private static bool _defaultIconLoaded;

    /// <summary>
    /// Sets the bundled Ryn icon as the window/taskbar icon when the app hasn't supplied its own via
    /// <see cref="RynOptions.IconPath"/>. The PNG is embedded in this assembly and loaded from memory
    /// (no temp file) through a saucer stash, so every Ryn app gets a branded default.
    /// </summary>
    private void ApplyDefaultIcon()
    {
        var data = DefaultIconBytes;
        if (data is null || data.Length == 0 || _window == null)
            return;

        fixed (byte* ptr = data)
        {
            var stash = Saucer.saucer_stash_new_from(ptr, (nuint)data.Length);
            int iconError;
            System.Runtime.CompilerServices.Unsafe.SkipInit(out iconError);
            var icon = Saucer.saucer_icon_new_from_stash(stash, &iconError);
            if (icon != null && iconError == 0)
            {
                Saucer.saucer_window_set_icon(_window, icon);
                Saucer.saucer_icon_free(icon);
            }
            // saucer copies the stash data into the icon; we still own and must free the stash.
            Saucer.saucer_stash_free(stash);
        }
    }

    private static byte[]? DefaultIconBytes
    {
        get
        {
            if (!_defaultIconLoaded)
            {
                _defaultIconLoaded = true;
                try
                {
                    using var stream = typeof(RynWindow).Assembly.GetManifestResourceStream("Ryn.Core.ryn-icon.png");
                    if (stream is not null)
                    {
                        using var ms = new MemoryStream();
                        stream.CopyTo(ms);
                        _defaultIconBytes = ms.ToArray();
                    }
                }
                catch (IOException) { /* fall back to no default icon */ }
            }
            return _defaultIconBytes;
        }
    }

    private void InjectTitleBarInsets()
    {
        double left = 0, top = 0;
        if (OperatingSystem.IsMacOS()) (left, top) = GetMacOsInsets();
        if (left > 0 || top > 0)
        {
            var leftPx = left.ToString("F0", System.Globalization.CultureInfo.InvariantCulture);
            var topPx = top.ToString("F0", System.Globalization.CultureInfo.InvariantCulture);
            var css = $"document.documentElement.style.setProperty('--ryn-titlebar-inset-left','{leftPx}px');" + $"document.documentElement.style.setProperty('--ryn-titlebar-inset-top','{topPx}px');";
#pragma warning disable CA2012
            _rynWebView!.InjectScriptAsync(css);
#pragma warning restore CA2012
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    private (double Left, double Top) GetMacOsInsets()
    {
        nuint size; System.Runtime.CompilerServices.Unsafe.SkipInit(out size);
        Saucer.saucer_window_native(_window, 0, null, &size);
        // Require at least sizeof(nint) so MemoryMarshal.Read<nint> can't over-read the stack buffer if saucer
        // ever reports a smaller size; saucer returns 8 (a pointer) today, so this never trips in practice (INT-11).
        if (size < (nuint)sizeof(nint) || size > 64) return (70, 28);
        Span<byte> buf = stackalloc byte[(int)size];
        fixed (byte* ptr = buf) { Saucer.saucer_window_native(_window, 0, ptr, &size); var nsWindow = System.Runtime.InteropServices.MemoryMarshal.Read<nint>(buf); if (nsWindow != 0) return MacOsTitleBar.GetTrafficLightInsets(nsWindow); }
        return (70, 28);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    private void ApplyMacOsTitleBar(bool overlay)
    {
        nuint size; System.Runtime.CompilerServices.Unsafe.SkipInit(out size);
        Saucer.saucer_window_native(_window, 0, null, &size);
        // Require at least sizeof(nint) before reading the pointer; under-size would over-read the stack buffer
        // (INT-11). saucer reports 8 in practice, so this lower bound is defensive only.
        if (size < (nuint)sizeof(nint) || size > 64) return;
        Span<byte> buf = stackalloc byte[(int)size];
        fixed (byte* ptr = buf) { Saucer.saucer_window_native(_window, 0, ptr, &size); var nsWindow = System.Runtime.InteropServices.MemoryMarshal.Read<nint>(buf); if (nsWindow != 0) MacOsTitleBar.Apply(nsWindow, overlay); }
    }

    /// <summary>
    /// Starts a native macOS drag from the retained mousedown event, after verifying the verdict point
    /// (page CSS pixels, scaled to points here) matches that event. Invoked by the injected title-bar
    /// script's live-DOM verdict; no-op off macOS — the script calls <see cref="StartDrag"/> there instead.
    /// </summary>
    public void BeginNativeDrag(double x, double y) => RunOnUi(() =>
    {
        if (_window == null || !OperatingSystem.IsMacOS()) return;
        var handle = GetNativeWindowHandle();
        if (handle != 0) MacOsTitleBar.BeginDrag(handle, x, y, EffectiveCoordinateScale);
    });

    public void SetTrafficLightPosition(TrafficLightPosition position) =>
        RunOnUi(() => { if (_window != null && OperatingSystem.IsMacOS()) ApplyMacOsTrafficLight(position.X, position.Y); });

    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    private void ApplyMacOsTrafficLight(double x, double y)
    {
        var handle = GetNativeWindowHandle();
        if (handle != 0) MacOsTitleBar.SetTrafficLightPosition(handle, x, y);
    }
    /// <summary>
    /// The underlying saucer window handle (a <c>saucer_window*</c>), or 0 after disposal. For plugin
    /// backends that create additional native objects against this window — e.g. secondary webview panes
    /// via <c>saucer_webview_options_new</c>. Only meaningful on the UI thread while the window is live.
    /// </summary>
    internal nint SaucerWindowHandle => _disposed ? 0 : (nint)_window;

    /// <summary>
    /// Returns the platform window handle behind this window (NSWindow* on macOS, HWND on Windows, the
    /// toolkit window on Linux — saucer's stable native index 0), or 0 when the native window is gone or
    /// saucer reports an unexpected size. For plugin backends that must attach to the real window.
    /// </summary>
    internal nint GetNativeWindowHandle() => _disposed ? 0 : GetNativeWindowHandleCore();

    private nint GetNativeWindowHandleCore()
    {
        if (_window == null) return 0;
        nuint size; System.Runtime.CompilerServices.Unsafe.SkipInit(out size);
        Saucer.saucer_window_native(_window, 0, null, &size);
        if (size < (nuint)sizeof(nint) || size > 64) return 0;
        Span<byte> buf = stackalloc byte[(int)size];
        fixed (byte* ptr = buf)
        {
            Saucer.saucer_window_native(_window, 0, ptr, &size);
            return System.Runtime.InteropServices.MemoryMarshal.Read<nint>(buf);
        }
    }

    private void SubscribeWindowEvents()
    {
        Saucer.saucer_window_on(_window, saucer_window_event.SAUCER_WINDOW_EVENT_CLOSE, (void*)(delegate* unmanaged[Cdecl]<saucer_window*, void*, saucer_policy>)&OnWindowClose, 1, _selfHandle);
        Saucer.saucer_window_on(_window, saucer_window_event.SAUCER_WINDOW_EVENT_CLOSED, (void*)(delegate* unmanaged[Cdecl]<saucer_window*, void*, void>)&OnWindowClosed, 1, _selfHandle);
        Saucer.saucer_window_on(_window, saucer_window_event.SAUCER_WINDOW_EVENT_RESIZE, (void*)(delegate* unmanaged[Cdecl]<saucer_window*, int, int, void*, void>)&OnWindowResize, 1, _selfHandle);
        Saucer.saucer_window_on(_window, saucer_window_event.SAUCER_WINDOW_EVENT_FOCUS, (void*)(delegate* unmanaged[Cdecl]<saucer_window*, byte, void*, void>)&OnWindowFocus, 1, _selfHandle);
        Saucer.saucer_window_on(_window, saucer_window_event.SAUCER_WINDOW_EVENT_MAXIMIZE, (void*)(delegate* unmanaged[Cdecl]<saucer_window*, byte, void*, void>)&OnWindowMaximize, 1, _selfHandle);
        Saucer.saucer_window_on(_window, saucer_window_event.SAUCER_WINDOW_EVENT_MINIMIZE, (void*)(delegate* unmanaged[Cdecl]<saucer_window*, byte, void*, void>)&OnWindowMinimize, 1, _selfHandle);
        Saucer.saucer_webview_on(_webview, saucer_webview_event.SAUCER_WEBVIEW_EVENT_DOM_READY,
            (void*)(delegate* unmanaged[Cdecl]<saucer_webview*, void*, void>)&OnPageDomReady, 1, _selfHandle);

        if (OperatingSystem.IsLinux() && _options.TitleBarStyle == TitleBarStyle.Frameless)
        {
            var gtkWindow = GetNativeWindowHandle();
            _linuxResizeRealizeHandler = LinuxWindowResizeObserver.Install(gtkWindow, _selfHandle);
        }
    }

    internal void AttachLinuxResizeSurface(nint surface, nuint layoutHandler)
    {
        _linuxResizeSurface = surface;
        _linuxResizeLayoutHandler = layoutHandler;
    }

    internal void HandleNativeResize(int width, int height)
    {
        if (width <= 0 || height <= 0 || (_cachedWidth == width && _cachedHeight == height))
            return;

        _cachedWidth = width;
        _cachedHeight = height;
        if (_window != null && Saucer.saucer_window_maximized(_window) == 0)
        {
            _normalWidth = width;
            _normalHeight = height;
        }
        Resized?.Invoke(this, new WindowResizedEventArgs { Width = width, Height = height });
        _rynWebView?.EmitEvent("window.resized", $"{{\"width\":{width},\"height\":{height}}}");
        HandleNativeMove();
        SaveTrackedWindowState();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnPageDomReady(saucer_webview* webview, void* userdata)
    {
        var self = NativeCallbackHelper.Resolve<RynWindow>(userdata);
        NativeGuard.Invoke("RynWindow.OnPageDomReady", () =>
        {
            if (self._usesPageZoomFallback)
                self.ApplyPageZoomOnUi(self.GetPageZoom());
        });
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static saucer_policy OnWindowClose(saucer_window* window, void* userdata)
    {
        var self = NativeCallbackHelper.Resolve<RynWindow>(userdata);
        // On a throwing user Closing handler, default to ALLOW (let the window close) rather than crossing the
        // boundary — a stuck window would be worse than honoring the close (ARC-01/INT-01).
        return NativeGuard.Invoke("RynWindow.OnWindowClose", saucer_policy.SAUCER_POLICY_ALLOW, () =>
        {
            var args = new WindowClosingEventArgs();
            self.Closing?.Invoke(self, args);
            if (args.Cancel) { self._rynWebView?.EmitEvent("window.closeCancelled", "{}"); return saucer_policy.SAUCER_POLICY_BLOCK; }
            // The close is going ahead: run pre-destruction teardown while still inside the native close
            // event, before saucer snapshots the closed-event listeners (see CloseApproved docs).
            self.CloseApproved?.Invoke(self, EventArgs.Empty);
            return saucer_policy.SAUCER_POLICY_ALLOW;
        });
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnWindowClosed(saucer_window* window, void* userdata)
    {
        var self = NativeCallbackHelper.Resolve<RynWindow>(userdata);
        NativeGuard.Invoke("RynWindow.OnWindowClosed", () =>
        {
            self.SaveWindowState(window);
            self.Closed?.Invoke(self, EventArgs.Empty);
            self._closeTcs.TrySetResult();
            // Quit the loop only when the last window has closed (the host owns that decision); a multi-window
            // app keeps running while any other window is open. Replaces the old unconditional quit-on-any-close.
            self._host?.OnWindowClosedInternal(self);
        });
    }

    /// <summary>Captures the live window geometry at close and persists it. The move observer normally keeps
    /// the caches current; the final native read remains a teardown safety net.</summary>
    private void SaveWindowState(saucer_window* window)
    {
        if (_statePersistence is null) return;
        if (_usesCompositorPlacement)
        {
            var compositorMaximized = Saucer.saucer_window_maximized(window) != 0;
            int width, height;
            if (compositorMaximized)
            {
                width = Volatile.Read(ref _normalWidth);
                height = Volatile.Read(ref _normalHeight);
            }
            else
            {
                Saucer.saucer_window_size(window, &width, &height);
                _cachedWidth = width; _cachedHeight = height;
                _normalWidth = width; _normalHeight = height;
            }
            _statePersistence.Save(new WindowStateData
            {
                Width = width,
                Height = height,
                IsMaximized = compositorMaximized,
            });
            return;
        }
        var isMaximized = Saucer.saucer_window_maximized(window) != 0;
        if (!isMaximized)
        {
            // Refresh both live and normal caches from the final native geometry.
            int x, y, w, h;
            Saucer.saucer_window_position(window, &x, &y);
            Saucer.saucer_window_size(window, &w, &h);
            _cachedX = x; _cachedY = y; _cachedWidth = w; _cachedHeight = h;
            _normalX = x; _normalY = y; _normalWidth = w; _normalHeight = h;
        }
        // Persist the normal (non-maximized) geometry so a maximized close doesn't bake the maximized rect in as
        // the restore size; the IsMaximized flag drives re-maximizing on the next launch.
        _statePersistence.Save(new WindowStateData
        {
            Width = Volatile.Read(ref _normalWidth),
            Height = Volatile.Read(ref _normalHeight),
            X = Volatile.Read(ref _normalX),
            Y = Volatile.Read(ref _normalY),
            IsMaximized = isMaximized,
        });
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnWindowResize(saucer_window* window, int w, int h, void* userdata)
    {
        var self = NativeCallbackHelper.Resolve<RynWindow>(userdata);
        NativeGuard.Invoke("RynWindow.OnWindowResize", () =>
        {
            if (OperatingSystem.IsLinux() && self._options.TitleBarStyle == TitleBarStyle.Frameless)
                return;
            self.HandleNativeResize(w, h);
        });
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnWindowFocus(saucer_window* window, byte focused, void* userdata)
    {
        var self = NativeCallbackHelper.Resolve<RynWindow>(userdata);
        NativeGuard.Invoke("RynWindow.OnWindowFocus", () =>
        {
            if (focused != 0) { self.Focused?.Invoke(self, EventArgs.Empty); self._rynWebView?.EmitEvent("window.focused", "{}"); self.HandleNativeMove(); }
            else { self.Blurred?.Invoke(self, EventArgs.Empty); self._rynWebView?.EmitEvent("window.blurred", "{}"); }
        });
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnWindowMaximize(saucer_window* window, byte maximized, void* userdata)
    {
        var self = NativeCallbackHelper.Resolve<RynWindow>(userdata);
        NativeGuard.Invoke("RynWindow.OnWindowMaximize", () =>
        {
            var state = maximized != 0 ? WindowState.Maximized : WindowState.Normal;
            self._isMaximized = maximized != 0;
            self.StateChanged?.Invoke(self, new WindowStateChangedEventArgs { State = state });
            var stateName = state == WindowState.Maximized ? "maximized" : "normal";
            self._rynWebView?.EmitEvent("window.stateChanged", $"{{\"state\":\"{stateName}\"}}");
        });
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnWindowMinimize(saucer_window* window, byte minimized, void* userdata)
    {
        var self = NativeCallbackHelper.Resolve<RynWindow>(userdata);
        NativeGuard.Invoke("RynWindow.OnWindowMinimize", () =>
        {
            var state = minimized != 0 ? WindowState.Minimized : WindowState.Normal;
            self.StateChanged?.Invoke(self, new WindowStateChangedEventArgs { State = state });
            var stateName = state == WindowState.Minimized ? "minimized" : "normal";
            self._rynWebView?.EmitEvent("window.stateChanged", $"{{\"state\":\"{stateName}\"}}");
        });
    }


    private void SaveTrackedWindowState()
    {
        if (_statePersistence is null) return;
        _statePersistence.Save(new WindowStateData
        {
            Width = Volatile.Read(ref _normalWidth),
            Height = Volatile.Read(ref _normalHeight),
            X = Volatile.Read(ref _normalX),
            Y = Volatile.Read(ref _normalY),
            IsMaximized = _isMaximized,
        });
    }

    /// <summary>
    /// Clamps a create-time or restored origin onto a visible monitor. Prefers the monitor that
    /// contains the origin (or intersects the window); origins that miss every screen — including
    /// the Windows <c>-32000</c> sentinel — fall back to the first connected display. Falls back
    /// to the window's current screen, then the requested coordinates, if the display list is empty.
    /// </summary>
    private (int X, int Y) ClampToScreen(int x, int y, int width, int height)
    {
        var screens = _host is null
            ? Array.Empty<WindowPlacement.ScreenBounds>()
            : WindowPlacement.ReadScreens(_host.App);
        if (screens.Length > 0)
            return WindowPlacement.ClampToVisibleMonitor(x, y, width, height, screens);

        var screen = Saucer.saucer_window_screen(_window);
        if (screen == null) return (x, y);
        int sx, sy, sw, sh;
        Saucer.saucer_screen_position(screen, &sx, &sy);
        Saucer.saucer_screen_size(screen, &sw, &sh);
        Saucer.saucer_screen_free(screen);
        if (sw <= 0 || sh <= 0) return (x, y);
        return new WindowPlacement.ScreenBounds(sx, sy, sw, sh).Clamp(x, y, width, height);
    }

    /// <summary>Computes the top-left that centers the window on its current screen. Returns false (leaving the
    /// window put) if the screen bounds can't be read. Mirrors <see cref="ClampToScreen"/>'s native reads; must
    /// run on the UI thread.</summary>
    private bool TryComputeCenter(out int x, out int y)
    {
        x = 0; y = 0;
        var screen = Saucer.saucer_window_screen(_window);
        if (screen == null) return false;
        int sx, sy, sw, sh, w, h;
        Saucer.saucer_screen_position(screen, &sx, &sy);
        Saucer.saucer_screen_size(screen, &sw, &sh);
        Saucer.saucer_screen_free(screen);
        if (sw <= 0 || sh <= 0) return false;
        Saucer.saucer_window_size(_window, &w, &h);
        x = sx + Math.Max(0, (sw - w) / 2);
        y = sy + Math.Max(0, (sh - h) / 2);
        return true;
    }

    /// <summary>
    /// Frees this window's native handles after the saucer run loop returns: webview, then native window, then
    /// the per-window GCHandle. The host calls it for each window during its own teardown, then frees the
    /// application handle. The app-level posted-callback GCHandles are reclaimed by the host (INT-10).
    /// </summary>
    internal void DisposeNative()
    {
        if (_localServer is not null) { _localServer.DisposeAsync().AsTask().GetAwaiter().GetResult(); _localServer = null; }
        // Stop the theme poller deterministically once the saucer loop returns, rather than relying on the
        // public Dispose() or the finalizer backstop. This ends the per-tick child-process probe spawns
        // promptly at teardown (PAP-11/ARC-18). Dispose is idempotent, so a later Dispose() call is a harmless
        // no-op; nulling the field makes that explicit.
        _themeDetector?.Dispose(); _themeDetector = null;
        _rynWebView?.Dispose(); _rynWebView = null;
        if (_window != null)
        {
            WindowMoveObserver.Uninstall(GetNativeWindowHandleCore(), _moveObserverRegistration, _usesCompositorPlacement);
            _moveObserverRegistration = 0;
        }
        if (_window != null && OperatingSystem.IsLinux())
        {
            LinuxWindowResizeObserver.Uninstall(
                GetNativeWindowHandleCore(),
                _linuxResizeRealizeHandler,
                _linuxResizeSurface,
                _linuxResizeLayoutHandler);
            _linuxResizeRealizeHandler = 0;
            _linuxResizeSurface = 0;
            _linuxResizeLayoutHandler = 0;
        }
        if (_webview != null) { Saucer.saucer_webview_free(_webview); _webview = null; }
        if (_window != null) { Saucer.saucer_window_free(_window); _window = null; }
        if (_selfHandle != null) { NativeCallbackHelper.Free(_selfHandle); _selfHandle = null; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _themeDetector?.Dispose();
        _localServer?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _rynWebView?.Dispose();
        _closeTcs.TrySetCanceled();
    }
}
