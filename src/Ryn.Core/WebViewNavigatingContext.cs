namespace Ryn.Core;

/// <summary>Describes a webview navigation before the native engine commits it.</summary>
/// <param name="Url">The URL being navigated to.</param>
/// <param name="IsNewWindow">Whether the page asked to open the URL in a new window.</param>
/// <param name="IsRedirect">Whether the navigation is a redirect of an earlier one.</param>
/// <param name="IsUserInitiated">Whether a user gesture started the navigation.</param>
/// <param name="Window">The window whose webview raised the callback.</param>
public readonly record struct WebViewNavigatingContext(
    Uri Url,
    bool IsNewWindow,
    bool IsRedirect,
    bool IsUserInitiated,
    IRynWindow? Window = null);
