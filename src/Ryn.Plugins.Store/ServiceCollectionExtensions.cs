using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Ryn.Core;

namespace Ryn.Plugins.Store;

public static class StoreServiceCollectionExtensions
{
    /// <summary>
    /// Registers the store plugin. The default persistence directory is
    /// <c>&lt;LocalAppData&gt;/Ryn/&lt;ApplicationId&gt;/store</c>, private to the current user, where the id
    /// is <see cref="RynOptions.ApplicationId"/> when the app sets one and the entry assembly name
    /// otherwise (so two apps left on the framework default never share a store). Override with
    /// <c>configure</c> → <see cref="StoreOptions.DataDirectory"/> for tests or portable installs.
    /// </summary>
    public static IServiceCollection AddRynStore(this IServiceCollection services, Action<StoreOptions>? configure = null)
    {
        var options = new StoreOptions();
        configure?.Invoke(options);
        services.AddSingleton(options);
        services.AddSingleton(sp =>
        {
            var app = sp.GetService<RynOptions>();
            var applicationId = app is not null && app.IsSet(nameof(RynOptions.ApplicationId)) ? app.ApplicationId : null;
            return new StoreService(
                sp.GetRequiredService<StoreOptions>(),
                sp.GetService<IRynPaths>(),
                applicationId,
                sp.GetService<ILogger<StoreService>>());
        });
        services.AddSingleton<StorePlugin>();
        services.AddSingleton<IRynPlugin>(sp => sp.GetRequiredService<StorePlugin>());
        services.AddStoreCommands(); // generated
        return services;
    }
}
