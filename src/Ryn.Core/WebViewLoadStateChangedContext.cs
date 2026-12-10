namespace Ryn.Core;

/// <summary>
/// Describes a main-frame load starting or finishing. Raised on the window's UI thread.
/// </summary>
/// <param name="State">Whether the load started or finished.</param>
/// <param name="Url">
/// On <see cref="WebViewLoadState.Started"/>, the URL the engine was asked to load (the native load event carries
/// none, and the engine may still report the previous page). On <see cref="WebViewLoadState.Finished"/>, the URL
/// the webview ended up on, after any redirect.
/// </param>
/// <param name="Window">The window whose webview raised the callback.</param>
public readonly record struct WebViewLoadStateChangedContext(WebViewLoadState State, Uri Url, IRynWindow? Window);
