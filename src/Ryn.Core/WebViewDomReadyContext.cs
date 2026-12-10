namespace Ryn.Core;

/// <summary>
/// Describes the point where a main-frame document's DOM is ready for scripts. Raised once per document on the
/// window's UI thread.
/// </summary>
/// <param name="Window">The window whose webview raised the callback.</param>
public readonly record struct WebViewDomReadyContext(IRynWindow? Window);
