namespace Ryn.Core;

/// <summary>
/// Describes a webview navigation after the native engine commits it. On macOS this follows WKWebView's URL
/// property instead, which a host-initiated load changes before <see cref="WebViewNavigatingContext"/> is raised
/// and a reload does not change at all.
/// </summary>
/// <param name="Url">The URL the webview navigated to.</param>
/// <param name="Window">The window whose webview raised the callback.</param>
public readonly record struct WebViewNavigatedContext(Uri Url, IRynWindow? Window = null);
