namespace Ryn.Core;

/// <summary>
/// Describes a page asking the engine for a permission (camera, microphone, geolocation, …). Raised on the
/// window's UI thread, and the handler must decide before it returns.
/// </summary>
/// <param name="Permission">
/// The capabilities requested. One request can carry several flags (camera plus microphone from one
/// <c>getUserMedia</c> call on macOS and Linux), and <see cref="WebViewPermissionKind.None"/> means the engine did
/// not classify it.
/// </param>
/// <param name="Origin">
/// The scheme, host and port of the requesting page: the frame's URL on Windows, the top-level page on macOS and
/// Linux. Null when that page has no host-based origin (<c>about:blank</c>, <c>data:</c>).
/// </param>
/// <param name="Window">The window whose webview raised the callback.</param>
public readonly record struct WebViewPermissionRequestedContext(
    WebViewPermissionKind Permission,
    Uri? Origin,
    IRynWindow? Window);
