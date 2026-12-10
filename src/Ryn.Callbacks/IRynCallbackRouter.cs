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
    public void OnWebViewLoadStateChanged(WebViewLoadContext context, IServiceProvider services);

    /// <summary>Invokes this router's handlers for a webview permission request; the first deny wins.</summary>
    public WebViewPermissionDecision OnWebViewPermissionRequested(WebViewPermissionContext context, IServiceProvider services);
}
