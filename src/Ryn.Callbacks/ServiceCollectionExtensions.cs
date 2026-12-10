using Microsoft.Extensions.DependencyInjection;
using Ryn.Core;

namespace Ryn.Callbacks;

public static class RynCallbackServiceCollectionExtensions
{
    /// <summary>Adds source-generated callback dispatch to the application.</summary>
    public static IServiceCollection AddRynCallbacks(this IServiceCollection services)
    {
        services.AddSingleton<RynCallbackDispatcher>();
        services.AddSingleton<WebViewNavigatingHandler>(sp =>
            sp.GetRequiredService<RynCallbackDispatcher>().DispatchWebViewNavigating);
        services.AddSingleton<WebViewNavigatedHandler>(sp =>
            sp.GetRequiredService<RynCallbackDispatcher>().DispatchWebViewNavigated);
        services.AddSingleton<WebViewDomReadyHandler>(sp =>
            sp.GetRequiredService<RynCallbackDispatcher>().DispatchWebViewDomReady);
        services.AddSingleton<WebViewLoadStateChangedHandler>(sp =>
            sp.GetRequiredService<RynCallbackDispatcher>().DispatchWebViewLoadStateChanged);
        // Resolves to null unless a registered group decides permissions: Ryn only intercepts permission requests
        // for an app that asked to, and otherwise leaves them to the engine's own default.
        services.AddSingleton<WebViewPermissionRequestedHandler>(sp =>
        {
            var dispatcher = sp.GetRequiredService<RynCallbackDispatcher>();
            return dispatcher.HandlesWebViewPermissionRequested ? dispatcher.DispatchWebViewPermissionRequested : null!;
        });
        return services;
    }
}
