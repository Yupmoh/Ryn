namespace Ryn.Callbacks;

/// <summary>Callbacks that can be routed to source-generated handlers.</summary>
public enum RynCallbackKind
{
    /// <summary>Runs before a webview navigation and can block it.</summary>
    WebViewNavigating,

    /// <summary>Runs after a webview navigation completes.</summary>
    WebViewNavigated,

    /// <summary>Runs when a webview's DOM becomes ready.</summary>
    WebViewDomReady,

    /// <summary>Runs when a webview main-frame load starts or finishes.</summary>
    WebViewLoadStateChanged,

    /// <summary>
    /// Decides a page's permission request (camera, geolocation, …) synchronously. Registering one makes Ryn route
    /// every permission request of every window to the permission callbacks instead of the engine's default.
    /// </summary>
    WebViewPermissionRequested,
}
