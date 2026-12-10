using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Ryn.Core;

namespace Ryn.Callbacks;

/// <summary>Dispatches framework callbacks to source-generated routers in registration order.</summary>
public sealed partial class RynCallbackDispatcher
{
    private readonly IRynCallbackRouter[] _routers;
    private readonly IServiceProvider _services;

    public RynCallbackDispatcher(IEnumerable<IRynCallbackRouter> routers, IServiceProvider services)
    {
        _routers = routers.ToArray();
        _services = services;

        // Each [RynCallback] class only runs once its generated Add<ClassName>() registers its router, and only
        // if the Ryn.Callbacks generator ran over the app. Missing either leaves every callback silently inert.
        if (_routers.Length == 0 && services.GetService<ILogger<RynCallbackDispatcher>>() is { } logger)
            Log.NoCallbackGroups(logger);
    }

    /// <summary>Invokes navigating callbacks until one blocks the navigation.</summary>
    public NavigationDecision DispatchWebViewNavigating(WebViewNavigatingContext context)
    {
        for (var i = 0; i < _routers.Length; i++)
        {
            if (_routers[i].OnWebViewNavigating(context, _services) == NavigationDecision.Block)
                return NavigationDecision.Block;
        }

        return NavigationDecision.Allow;
    }

    /// <summary>Invokes all navigated callbacks.</summary>
    public void DispatchWebViewNavigated(WebViewNavigatedContext context)
    {
        for (var i = 0; i < _routers.Length; i++)
            _routers[i].OnWebViewNavigated(context, _services);
    }

    /// <summary>Invokes all dom-ready callbacks.</summary>
    public void DispatchWebViewDomReady(WebViewDomReadyContext context)
    {
        for (var i = 0; i < _routers.Length; i++)
            _routers[i].OnWebViewDomReady(context, _services);
    }

    /// <summary>Invokes all load-state callbacks.</summary>
    public void DispatchWebViewLoadStateChanged(WebViewLoadContext context)
    {
        for (var i = 0; i < _routers.Length; i++)
            _routers[i].OnWebViewLoadStateChanged(context, _services);
    }

    /// <summary>Invokes permission callbacks until one denies (deny wins, fail closed).</summary>
    public WebViewPermissionDecision DispatchWebViewPermissionRequested(WebViewPermissionContext context)
    {
        for (var i = 0; i < _routers.Length; i++)
        {
            if (_routers[i].OnWebViewPermissionRequested(context, _services) == WebViewPermissionDecision.Deny)
                return WebViewPermissionDecision.Deny;
        }

        return WebViewPermissionDecision.Grant;
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Warning, Message = "AddRynCallbacks() found no callback groups, so no [RynCallback] method will run. Register each class that declares [RynCallback] methods with its generated services.Add<ClassName>() extension.")]
        public static partial void NoCallbackGroups(ILogger logger);
    }
}
