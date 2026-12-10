namespace Ryn.Core;

/// <summary>
/// Handles a webview navigation before it is committed. Registered by Ryn.Callbacks via AddRynCallbacks().
/// </summary>
public delegate NavigationDecision WebViewNavigatingHandler(WebViewNavigatingContext context);

/// <summary>
/// Handles a webview navigation after it is committed. Registered by Ryn.Callbacks via AddRynCallbacks().
/// </summary>
public delegate void WebViewNavigatedHandler(WebViewNavigatedContext context);

/// <summary>
/// Handles the moment a webview's DOM becomes ready. Registered by Ryn.Callbacks via AddRynCallbacks().
/// </summary>
public delegate void WebViewDomReadyHandler(WebViewDomReadyContext context);

/// <summary>
/// Handles a webview main-frame load starting or finishing. Registered by Ryn.Callbacks via AddRynCallbacks().
/// </summary>
public delegate void WebViewLoadStateChangedHandler(WebViewLoadStateChangedContext context);

/// <summary>
/// Decides a webview permission request synchronously. Registered by Ryn.Callbacks via AddRynCallbacks() when a
/// registered callback group decides permissions; without one, Ryn leaves permission requests to the engine.
/// </summary>
public delegate WebViewPermissionDecision WebViewPermissionRequestedHandler(WebViewPermissionRequestedContext context);
