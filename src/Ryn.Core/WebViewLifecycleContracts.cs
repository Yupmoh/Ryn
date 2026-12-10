namespace Ryn.Core;

/// <summary>The synchronous decision for a webview permission request.</summary>
public enum WebViewPermissionDecision
{
    /// <summary>Refuse the request; the page sees the engine's permission-denied error.</summary>
    Deny,

    /// <summary>Grant the request.</summary>
    Grant,
}

/// <summary>
/// Describes the point where the page's DOM became ready (scripts can run against the loaded
/// document). Raised on the window's UI thread.
/// </summary>
public readonly record struct WebViewDomReadyContext(IRynWindow? Window);

/// <summary>
/// Describes a main-frame load transition. <see cref="Started"/> reports the URL the engine was
/// asked to load (captured from the pre-navigation callback); after it finishes, <see cref="Url"/>
/// is the committed URL. Raised on the window's UI thread.
/// </summary>
public readonly record struct WebViewLoadContext(IRynWindow? Window, bool Started, Uri Url);

/// <summary>
/// Describes a page permission request (camera, microphone, geolocation, …). Handlers must decide
/// synchronously and return <see cref="WebViewPermissionDecision"/>; without a registered handler the
/// request falls back to the engine default, which is to deny. Raised on the window's UI thread.
/// </summary>
public readonly record struct WebViewPermissionContext(
    IRynWindow? Window,
    WebViewPermissionKind Permission,
    Uri? Origin);
