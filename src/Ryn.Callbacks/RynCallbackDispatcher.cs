using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Ryn.Core;

namespace Ryn.Callbacks;

/// <summary>Dispatches framework callbacks to source-generated routers in registration order.</summary>
public sealed partial class RynCallbackDispatcher
{
    private readonly IRynCallbackRouter[] _routers;
    private readonly IRynCallbackRouter[] _permissionRouters;
    private readonly IServiceProvider _services;

    public RynCallbackDispatcher(IEnumerable<IRynCallbackRouter> routers, IServiceProvider services)
    {
        _routers = routers.ToArray();
        _permissionRouters = Array.FindAll(_routers, static router => router.HandlesWebViewPermissionRequested);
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
    public void DispatchWebViewLoadStateChanged(WebViewLoadStateChangedContext context)
    {
        for (var i = 0; i < _routers.Length; i++)
            _routers[i].OnWebViewLoadStateChanged(context, _services);
    }

    /// <summary>Whether any registered group decides permission requests.</summary>
    internal bool HandlesWebViewPermissionRequested => _permissionRouters.Length > 0;

    /// <summary>
    /// Asks every group that decides permissions, in registration order. The first <see cref="WebViewPermissionDecision.Deny"/>
    /// stops dispatch; the request is granted only when at least one group granted it and none denied.
    /// </summary>
    public WebViewPermissionDecision DispatchWebViewPermissionRequested(WebViewPermissionRequestedContext context)
    {
        for (var i = 0; i < _permissionRouters.Length; i++)
        {
            if (_permissionRouters[i].OnWebViewPermissionRequested(context, _services) == WebViewPermissionDecision.Deny)
                return WebViewPermissionDecision.Deny;
        }

        return HandlesWebViewPermissionRequested ? WebViewPermissionDecision.Grant : WebViewPermissionDecision.Deny;
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Warning, Message = "AddRynCallbacks() found no callback groups, so no [RynCallback] method will run. Register each class that declares [RynCallback] methods with its generated services.Add<ClassName>() extension.")]
        public static partial void NoCallbackGroups(ILogger logger);
    }
}
