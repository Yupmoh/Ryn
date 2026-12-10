using Ryn.Core;

namespace Ryn.Callbacks;

/// <summary>Routes framework callbacks directly to generated application handlers.</summary>
public interface IRynCallbackRouter
{
    /// <summary>Invokes this router's handlers before a webview navigation.</summary>
    public NavigationDecision OnWebViewNavigating(WebViewNavigatingContext context, IServiceProvider services);

    /// <summary>Invokes this router's handlers after a webview navigation.</summary>
    public void OnWebViewNavigated(WebViewNavigatedContext context, IServiceProvider services);

    /// <summary>Invokes this router's handlers when a webview's DOM becomes ready.</summary>
    public void OnWebViewDomReady(WebViewDomReadyContext context, IServiceProvider services);

    /// <summary>Invokes this router's handlers when a webview main-frame load starts or finishes.</summary>
    public void OnWebViewLoadStateChanged(WebViewLoadStateChangedContext context, IServiceProvider services);

    /// <summary>
    /// Whether this router's group declares a <see cref="RynCallbackKind.WebViewPermissionRequested"/> callback.
    /// Only such routers are asked to decide permission requests.
    /// </summary>
    public bool HandlesWebViewPermissionRequested { get; }

    /// <summary>Invokes this router's permission handler; only called when <see cref="HandlesWebViewPermissionRequested"/>.</summary>
    public WebViewPermissionDecision OnWebViewPermissionRequested(
        WebViewPermissionRequestedContext context,
        IServiceProvider services);
}
