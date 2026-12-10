using Microsoft.Extensions.DependencyInjection;
using Ryn.Core;
using Ryn.Ipc;

namespace Ryn.Plugins.Http;

public static class HttpServiceCollectionExtensions
{
    /// <summary>
    /// Registers the http plugin. Deny-by-default: with no scopes the page cannot fetch anything.
    /// Configure scopes programmatically (<c>configure</c> → <see cref="HttpOptions.AllowedScopes"/>),
    /// in <c>ryn.json</c> (<c>"http": { "allow": ["fetch"], "urlScope": ["https://api.example.com/**"] }</c>),
    /// or both — when ryn.json declares urlScopes they are the ceiling the programmatic ones must also satisfy.
    /// </summary>
    public static IServiceCollection AddRynHttp(this IServiceCollection services, Action<HttpOptions>? configure = null)
    {
        var options = new HttpOptions();
        configure?.Invoke(options);
        services.AddSingleton(sp =>
        {
            var caps = sp.GetService<RynCapabilities>();
            if (caps is not null)
                HttpCapabilityScopeMerger.MergeUrlScopes(options, caps.GetScope("http"));
            return options;
        });
        services.AddSingleton<HttpFetchService>();
        services.AddSingleton<HttpPlugin>();
        services.AddSingleton<IRynPlugin>(sp => sp.GetRequiredService<HttpPlugin>());
        services.AddHttpCommands(); // generated
        return services;
    }
}
