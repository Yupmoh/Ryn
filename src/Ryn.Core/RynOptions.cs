using System.Reflection;
using System.Runtime.CompilerServices;

namespace Ryn.Core;

/// <summary>Configuration options for a Ryn application window and webview.</summary>
public sealed class RynOptions
{
    // Tracks which scalar properties were explicitly assigned (whether to a non-default or even a
    // default value). The options-layering merge (RynApplicationBuilder.Build) uses this to copy ONLY
    // user-set properties over configuration-bound ones, so a programmatic RynOptions that never touched
    // e.g. Width no longer clobbers an appsettings.json Ryn:Width with the bare default. Ordinal compare:
    // keys are compile-time C# property names. Not part of the public surface; AOT-safe (no reflection).
    private readonly HashSet<string> _setProperties = new(StringComparer.Ordinal);

    /// <summary>The <see cref="ApplicationId"/> every app has until it sets its own.</summary>
    internal const string DefaultApplicationId = "com.ryn.app";

    // Backing fields. Defaults live here so an untouched property reads its default without being marked
    // "set". Each public setter routes through Set(...) to record the assignment via [CallerMemberName].
    private string _applicationId = DefaultApplicationId;
    private string _title = "Ryn Application";
    private int _width = 800;
    private int _height = 600;
    private int _x;
    private int _y;
    private bool _isMaximized;
    private int _minWidth;
    private int _minHeight;
    private int _maxWidth;
    private int _maxHeight;
    private bool _resizable = true;
    private TitleBarStyle _titleBarStyle = TitleBarStyle.Native;
    private double _titleBarAutoDragHeight;
    private TrafficLightPosition? _trafficLight;
    private BackdropMaterial _backdrop = BackdropMaterial.None;
    private bool _transparent;
    private bool _clickThrough;
    private bool _hardwareAcceleration = true;
    private LinuxRenderingMode _linuxRenderingMode = LinuxRenderingMode.Auto;
    private LinuxDisplayBackend _linuxDisplayBackend = LinuxDisplayBackend.Auto;
    private Uri? _url;
    private string? _html;
    private string? _contentDirectory;
    private bool _useLocalServer;
    private bool _useHttps;
    private int _localServerPort = 7421;
    private string? _iconPath;
    private bool _devTools;
    private bool _useEmbeddedContent;
    private bool _persistWindowState;
    private bool _captureUnhandledExceptions;
    private bool _disableDefaultLogging;
    private bool _crossOriginIsolation;
    private long _maxRequestBodyBytes = 32L * 1024 * 1024;
    private TimeSpan _ipcCommandTimeout = TimeSpan.FromSeconds(30);
    private string? _singleInstanceId;

    /// <summary>Reverse-DNS application identifier (e.g. "com.example.myapp").</summary>
    public string ApplicationId { get => _applicationId; set => Set(ref _applicationId, value); }

    /// <summary>The application window title.</summary>
    public string Title { get => _title; set => Set(ref _title, value); }

    /// <summary>Initial window width in pixels.</summary>
    public int Width { get => _width; set => Set(ref _width, value); }

    /// <summary>Initial window height in pixels.</summary>
    public int Height { get => _height; set => Set(ref _height, value); }

    /// <summary>
    /// Initial windowed origin X, in screen coordinates. Unset keeps the platform default
    /// (typically centered). Applied when the native window is created, before the first paint.
    /// Off-screen or invalid values (including the Windows <c>-32000</c> sentinel) are clamped
    /// onto a visible monitor. Ignored on native Wayland, where the compositor owns placement.
    /// </summary>
    public int X { get => _x; set => Set(ref _x, value); }

    /// <summary>
    /// Initial windowed origin Y, in screen coordinates. Unset keeps the platform default
    /// (typically centered). Applied when the native window is created, before the first paint.
    /// Off-screen or invalid values (including the Windows <c>-32000</c> sentinel) are clamped
    /// onto a visible monitor. Ignored on native Wayland, where the compositor owns placement.
    /// </summary>
    public int Y { get => _y; set => Set(ref _y, value); }

    /// <summary>
    /// When true, the window is mapped maximized on first show with no windowed flash.
    /// Unset keeps today's restored (windowed) default. After first map,
    /// <see cref="IRynWindow.ToggleMaximize"/> still controls maximize.
    /// </summary>
    public bool IsMaximized { get => _isMaximized; set => Set(ref _isMaximized, value); }

    /// <summary>Minimum width in pixels the user can resize the window to (0 = no minimum). Enforced natively by
    /// the OS, so the window simply can't be dragged smaller.</summary>
    public int MinWidth { get => _minWidth; set => Set(ref _minWidth, value); }

    /// <summary>Minimum height in pixels the user can resize the window to (0 = no minimum). Enforced natively.</summary>
    public int MinHeight { get => _minHeight; set => Set(ref _minHeight, value); }

    /// <summary>Maximum width in pixels the user can resize the window to (0 = no maximum). Enforced natively.</summary>
    public int MaxWidth { get => _maxWidth; set => Set(ref _maxWidth, value); }

    /// <summary>Maximum height in pixels the user can resize the window to (0 = no maximum). Enforced natively.</summary>
    public int MaxHeight { get => _maxHeight; set => Set(ref _maxHeight, value); }

    /// <summary>Whether the window can be resized by the user.</summary>
    public bool Resizable { get => _resizable; set => Set(ref _resizable, value); }

    /// <summary>Controls the window title bar appearance.</summary>
    public TitleBarStyle TitleBarStyle { get => _titleBarStyle; set => Set(ref _titleBarStyle, value); }

    /// <summary>
    /// Height in CSS pixels of an automatic drag strip along the top of the page (0 = off). Inside the strip,
    /// any point that is not an interactive element (buttons, inputs, links, <c>data-webview-ignore</c>, …)
    /// and is not covered by an overlay extending below the strip drags the window — no
    /// <c>data-webview-drag</c> markup needed. Applies to every non-<see cref="TitleBarStyle.Native"/> style,
    /// on every platform. See docs/custom-title-bars.md.
    /// </summary>
    public double TitleBarAutoDragHeight { get => _titleBarAutoDragHeight; set => Set(ref _titleBarAutoDragHeight, value); }

    /// <summary>
    /// Position of the macOS traffic-light buttons — the close button's top-left, in points from the window's
    /// top-left. Set it to vertically center the lights in a taller custom title bar (they hug the top edge by
    /// default). <c>null</c> keeps the platform default. No effect off macOS. Re-applied on resize.
    /// </summary>
    public TrafficLightPosition? TrafficLightPosition { get => _trafficLight; set => Set(ref _trafficLight, value); }

    /// <summary>Whether the window background is transparent.</summary>
    public bool Transparent { get => _transparent; set => Set(ref _transparent, value); }

    /// <summary>
    /// The window's translucent backdrop material. Non-<see cref="BackdropMaterial.None"/> values make the
    /// window/webview background transparent so the material shows through — give the page a (semi-)transparent
    /// background. Degrades to <see cref="BackdropMaterial.None"/> where the OS can't render it; check the
    /// applied value with <see cref="IRynWindow.GetBackdrop"/>.
    /// </summary>
    public BackdropMaterial Backdrop { get => _backdrop; set => Set(ref _backdrop, value); }

    /// <summary>Whether the window ignores mouse input, letting clicks fall through to whatever is beneath it.
    /// Combine with <see cref="Transparent"/>, a frameless <see cref="TitleBarStyle"/> and always-on-top for
    /// overlay/HUD-style windows. Changeable at runtime via <see cref="IRynWindow.SetClickThrough"/>.</summary>
    public bool ClickThrough { get => _clickThrough; set => Set(ref _clickThrough, value); }

    /// <summary>
    /// Whether the webview renders with GPU hardware acceleration. Default true (the engine's own default).
    /// Set false to force software rendering — a compatibility escape hatch for flaky GPU drivers (notably some
    /// Linux/WebKitGTK setups) or virtualized/headless environments. Leaving it on is what you want for canvas,
    /// WebGL and WebGPU workloads; turning it off makes those much slower. Applied once, before the webview is
    /// created, so it cannot change for a live window.
    /// </summary>
    public bool HardwareAcceleration { get => _hardwareAcceleration; set => Set(ref _hardwareAcceleration, value); }

    /// <summary>
    /// Selects how WebKitGTK transfers rendered frames to the Linux host window. The default
    /// <see cref="LinuxRenderingMode.Auto"/> lets WebKitGTK use its efficient DMA-BUF path.
    /// <see cref="LinuxRenderingMode.SharedMemory"/> is a compatibility mode for systems where that path is
    /// unstable, notably affected NVIDIA/Wayland configurations. Applied process-wide when the application is
    /// built, before plugins or native GTK/WebKit initialization; it does not disable WebKit hardware
    /// acceleration. Has no effect outside Linux.
    /// </summary>
    public LinuxRenderingMode LinuxRenderingMode { get => _linuxRenderingMode; set => Set(ref _linuxRenderingMode, value); }

    /// <summary>
    /// Selects the GTK display backend on Linux. <see cref="LinuxDisplayBackend.Auto"/> preserves GTK's
    /// normal backend selection, <see cref="LinuxDisplayBackend.Wayland"/> requires native Wayland, and
    /// <see cref="LinuxDisplayBackend.X11"/> requires X11 (through XWayland in a Wayland session).
    /// Applied process-wide when the application is built, before plugins or native GTK initialization. Has no
    /// effect outside Linux.
    /// </summary>
    public LinuxDisplayBackend LinuxDisplayBackend { get => _linuxDisplayBackend; set => Set(ref _linuxDisplayBackend, value); }

    /// <summary>
    /// URL to navigate to on startup. Mutually exclusive with <see cref="Html"/> and <see cref="ContentDirectory"/>.
    /// In a debug build launched by <c>ryn dev</c> with a configured dev server, the <c>http</c> loopback URL
    /// from the <c>RYN_DEV_URL</c> dev-handshake variable overrides whatever is set here (CMP-07, docs/dev-loop.md).
    /// </summary>
    public Uri? Url { get => _url; set => Set(ref _url, value); }

    /// <summary>Raw HTML string to load on startup. Mutually exclusive with <see cref="Url"/> and <see cref="ContentDirectory"/>.</summary>
    public string? Html { get => _html; set => Set(ref _html, value); }

    /// <summary>Directory containing static web content (HTML/CSS/JS) to serve via the ryn:// scheme. A relative path
    /// is resolved against the app directory (<see cref="AppContext.BaseDirectory"/>), not the current directory.</summary>
    public string? ContentDirectory { get => _contentDirectory; set => Set(ref _contentDirectory, value); }

    /// <summary>Whether to serve content through a local HTTP server instead of the custom scheme.</summary>
    public bool UseLocalServer { get => _useLocalServer; set => Set(ref _useLocalServer, value); }

    /// <summary>
    /// Deprecated: the local server is plain HTTP on loopback (which is already a browser "secure context",
    /// so crypto/clipboard APIs work). Kept for source compatibility; setting it has no effect.
    /// </summary>
    public bool UseHttps { get => _useHttps; set => Set(ref _useHttps, value); }

    /// <summary>
    /// Fixed loopback port for the local content/IPC server (<see cref="UseLocalServer"/>). A stable port
    /// means a stable <c>http://localhost:{port}</c> origin you can whitelist in your API's CORS config.
    /// Falls back to nearby ports, then an OS-assigned port, if taken. Default 7421.
    /// </summary>
    public int LocalServerPort { get => _localServerPort; set => Set(ref _localServerPort, value); }

    /// <summary>Path to the window icon file.</summary>
    public string? IconPath { get => _iconPath; set => Set(ref _iconPath, value); }

    /// <summary>Whether browser developer tools are enabled.</summary>
    public bool DevTools { get => _devTools; set => Set(ref _devTools, value); }

    /// <summary>
    /// Whether to serve the web content the bundler embedded into the binary. When left unset, the
    /// bundler-stamped assembly metadata (<c>Ryn.UseEmbeddedContent</c>) decides; setting it explicitly always
    /// wins. The content is served from memory by the ryn:// scheme handler — no on-disk extraction.
    /// </summary>
    public bool UseEmbeddedContent { get => _useEmbeddedContent; set => Set(ref _useEmbeddedContent, value); }

    /// <summary>The embedded content loaded into memory by the builder when <see cref="UseEmbeddedContent"/> is
    /// on and no <see cref="ContentDirectory"/> is set. Not a configurable option — populated by the host.</summary>
    internal Internal.EmbeddedContentStore? EmbeddedContent { get; set; }

    /// <summary>Whether to automatically save and restore window position and size.</summary>
    public bool PersistWindowState { get => _persistWindowState; set => Set(ref _persistWindowState, value); }

    /// <summary>
    /// When true, install process-global handlers for AppDomain-unhandled and unobserved-task exceptions
    /// (in addition to the event-loop catch), surfaced via <see cref="RynApplication.UnhandledException"/>.
    /// Lets an app install a crash logger. Default false.
    /// </summary>
    public bool CaptureUnhandledExceptions { get => _captureUnhandledExceptions; set => Set(ref _captureUnhandledExceptions, value); }

    /// <summary>
    /// Opt out of the default console/debug logging providers that <see cref="RynApplication"/> registers.
    /// When true, no provider is added automatically and logging stays silent unless the app registers its
    /// own via <see cref="RynApplicationBuilder.ConfigureServices"/>. Default false (framework Critical/Error
    /// messages — e.g. a plugin that failed to initialize — are visible out of the box).
    /// </summary>
    public bool DisableDefaultLogging { get => _disableDefaultLogging; set => Set(ref _disableDefaultLogging, value); }

    /// <summary>
    /// When true, static-content responses (the ryn:// scheme handler and the local HTTP server) send
    /// <c>Cross-Origin-Opener-Policy: same-origin</c>, <c>Cross-Origin-Embedder-Policy: require-corp</c> and
    /// <c>Cross-Origin-Resource-Policy: same-origin</c>. That makes the page <c>crossOriginIsolated</c> and
    /// enables <c>SharedArrayBuffer</c> — required by multithreaded WebAssembly (threaded Emscripten/Godot-web
    /// builds, Rust/WASM threads) and multithreaded Blazor WASM. Default false. Plain WebGL/WebGPU/canvas and
    /// OffscreenCanvas+Worker rendering do NOT need it. Caveat: with isolation on, cross-origin subresources
    /// (e.g. a CDN) must send their own CORP/CORS headers or the browser blocks them. Applied per response, so
    /// it takes effect on the next content load.
    /// <para><b>Secure-context requirement:</b> <c>crossOriginIsolated</c> also requires a secure context. The
    /// local HTTP server path (<see cref="UseLocalServer"/>, <c>http://localhost</c>) qualifies; the default
    /// <c>ryn://</c> custom scheme may not be treated as a secure context on some engines (notably WebKit on
    /// macOS/Linux), in which case the headers are correct but <c>crossOriginIsolated</c> stays false. If you
    /// need <c>SharedArrayBuffer</c>, pair this with <see cref="UseLocalServer"/>.</para>
    /// </summary>
    public bool CrossOriginIsolation { get => _crossOriginIsolation; set => Set(ref _crossOriginIsolation, value); }

    /// <summary>Maximum number of bytes accepted in a local-server request body. Default is 32 MiB.</summary>
    public long MaxRequestBodyBytes { get => _maxRequestBodyBytes; set => Set(ref _maxRequestBodyBytes, value); }

    /// <summary>Maximum time JavaScript IPC commands may wait for a host response. Default is 30 seconds.</summary>
    public TimeSpan IpcCommandTimeout { get => _ipcCommandTimeout; set => Set(ref _ipcCommandTimeout, value); }

    /// <summary>
    /// Identity that turns on single-instance coordination: one running instance per user per id.
    /// <see langword="null"/> (the default) keeps multi-instance behavior. Set it with
    /// <see cref="RynApplicationBuilder.UseSingleInstance"/> or the <c>Ryn:SingleInstanceId</c> configuration key.
    /// </summary>
    public string? SingleInstanceId { get => _singleInstanceId; set => Set(ref _singleInstanceId, value); }

    /// <summary>Custom URL schemes to register for deep linking (e.g., "myapp").</summary>
    public IList<string> DeepLinkSchemes { get; } = new List<string>();

    /// <summary>Additional origins allowed to access IPC commands.</summary>
    public IList<string> AllowedOrigins { get; } = new List<string>();

    /// <summary>Whether <see cref="Url"/>'s origin is trusted for IPC: the bridge and, for a loopback dev URL, an
    /// IPC-only server. False only for a window a page opened over a URL whose origin the app did not already
    /// trust (see <see cref="Internal.NativeAppHost.ProjectWindowOptions"/>).</summary>
    internal bool TrustUrlOrigin { get; set; } = true;

    /// <summary>
    /// Custom webview URL schemes to register with the engine before the webview is created, so an app
    /// can serve its own scheme via <see cref="RynWebView.RegisterCustomScheme"/>. The reserved <c>ryn</c>
    /// scheme (built-in IPC/content transport) is rejected, and registering a handler for a scheme not
    /// declared here throws — schemes must be declared up front because they can only be registered with
    /// the engine before the webview exists.
    /// </summary>
    public IList<string> CustomSchemes { get; } = new List<string>();
    /// <summary>Handlers attached to the declared custom schemes before initial navigation.</summary>
    internal IList<RynCustomScheme> CustomSchemeHandlers { get; } = new List<RynCustomScheme>();

    /// <summary>
    /// Engine-specific flags passed to the underlying webview before it is created — the lever for opting into
    /// experimental rendering features. The syntax is <b>not portable</b> across platforms, because each OS uses
    /// a different engine:
    /// <list type="bullet">
    /// <item>Windows (WebView2/Chromium): Chromium command-line switches, e.g. <c>--enable-unsafe-webgpu</c>,
    /// <c>--ignore-gpu-blocklist</c>, <c>--enable-features=Vulkan</c>.</item>
    /// <item>Linux (WebKitGTK): WebKit feature/setting flags.</item>
    /// <item>macOS (WKWebView): <c>key=value</c> pairs applied to <c>WKWebViewConfiguration</c> (value parsed as
    /// JSON); a flag with no <c>=</c> is ignored.</item>
    /// </list>
    /// Guard platform-specific flags behind an OS check so a Chromium switch isn't handed to WebKit. Empty by
    /// default. Applied once, before webview creation.
    /// </summary>
    public IList<string> BrowserFlags { get; } = new List<string>();

    /// <summary>True when <paramref name="propertyName"/> was explicitly assigned on this instance.</summary>
    internal bool IsSet(string propertyName) => _setProperties.Contains(propertyName);

    /// <summary>
    /// The key for every piece of per-app state Ryn keeps outside the app: the single-instance election,
    /// the launch-at-login entry, the store and window-state directories, and the sidecar lock directory.
    /// It is <see cref="ApplicationId"/> when the app set one, otherwise the entry assembly name: the unset
    /// <see cref="ApplicationId"/> default is shared by every Ryn app, so state keyed by it would collide
    /// between unrelated apps. The native app id saucer receives still comes from <see cref="ApplicationId"/>.
    /// </summary>
    internal string AppUniqueId => ResolveAppUniqueId(Assembly.GetEntryAssembly()?.GetName().Name);

    /// <summary><see cref="AppUniqueId"/> with the entry assembly name supplied (tests vary it). Without an
    /// entry assembly name it falls back to <see cref="ApplicationId"/>.</summary>
    internal string ResolveAppUniqueId(string? entryAssemblyName) =>
        IsSet(nameof(ApplicationId)) || string.IsNullOrWhiteSpace(entryAssemblyName) ? ApplicationId : entryAssemblyName;

    private void Set<T>(ref T field, T value, [CallerMemberName] string propertyName = "")
    {
        field = value;
        _setProperties.Add(propertyName);
    }
}

/// <summary>Selects the GTK display backend used by Ryn on Linux.</summary>
public enum LinuxDisplayBackend
{
    /// <summary>Let GTK select the display backend from the current desktop session.</summary>
    Auto,

    /// <summary>Require the native Wayland backend.</summary>
    Wayland,

    /// <summary>Require the X11 backend, using XWayland when available in a Wayland session.</summary>
    X11,
}

/// <summary>Controls how WebKitGTK transfers rendered frames to the host window on Linux.</summary>
public enum LinuxRenderingMode
{
    /// <summary>Let WebKitGTK select its normal rendering transport, usually accelerated DMA-BUF.</summary>
    Auto,

    /// <summary>
    /// Force shared-memory frame transport while retaining WebKit hardware acceleration. Use as a
    /// compatibility mode for DMA-BUF lifetime or driver issues.
    /// </summary>
    SharedMemory,
}

/// <summary>
/// The window's backdrop material — a translucent blur behind a transparent webview background.
/// Support is per-OS: macOS renders all non-<see cref="None"/> values via NSVisualEffectView;
/// Windows 11 (22H2+) maps <see cref="Mica"/>/<see cref="Acrylic"/>/<see cref="Blur"/> to the DWM
/// system backdrop; older Windows and Linux report <see cref="None"/>. Query the applied value with
/// <c>IRynWindow.GetBackdrop()</c> (or <c>window.getBackdrop</c>) and fall back when it degrades.
/// </summary>
public enum BackdropMaterial
{
    /// <summary>Opaque window (the default).</summary>
    None,

    /// <summary>A general translucent blur (macOS full-window vibrancy; Windows acrylic).</summary>
    Blur,

    /// <summary>A stronger, more saturated blur (macOS vibrancy; Windows acrylic).</summary>
    Acrylic,

    /// <summary>A subtle desktop-tinted material (Windows 11 mica; macOS approximates with vibrancy).</summary>
    Mica,
}

/// <summary>
/// The macOS traffic-light buttons' position: the close button's top-left corner, in points measured from
/// the window's top-left. The miniaturize and zoom buttons keep their native spacing to the right.
/// </summary>
public readonly record struct TrafficLightPosition(double X, double Y);

/// <summary>Controls the appearance and behavior of the window title bar.</summary>
public enum TitleBarStyle
{
    /// <summary>Standard platform-native title bar.</summary>
    Native,

    /// <summary>Title bar is hidden but window chrome (traffic lights/buttons) remains.</summary>
    Hidden,

    /// <summary>Title bar content overlays the webview with transparent background.</summary>
    Overlay,

    /// <summary>No title bar or window chrome; the webview fills the entire window.</summary>
    Frameless,
}
