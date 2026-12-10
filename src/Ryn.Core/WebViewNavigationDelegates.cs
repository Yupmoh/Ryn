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
public delegate void WebViewLoadHandler(WebViewLoadContext context);

/// <summary>
/// Handles a webview permission request and decides it synchronously. Registered by Ryn.Callbacks via
/// AddRynCallbacks().
/// </summary>
public delegate WebViewPermissionDecision WebViewPermissionHandler(WebViewPermissionContext context);
