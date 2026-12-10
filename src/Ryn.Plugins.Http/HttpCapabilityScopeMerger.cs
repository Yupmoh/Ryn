using Ryn.Ipc;

namespace Ryn.Plugins.Http;

internal static class HttpCapabilityScopeMerger
{
    /// <summary>
    /// Merges the ryn.json <c>http.urlScope</c> into <see cref="HttpOptions"/>. Following the fs.scope
    /// pattern: when <c>ryn.json</c> declares URL scopes they act as an additional ceiling — a fetch
    /// must match the programmatic scopes <em>and</em> the declared capability scopes. An empty
    /// <c>"urlScope": []</c> is an explicit deny-all that overrides the programmatic scopes. When
    /// <c>ryn.json</c> declares no urlScope the programmatic scopes apply as-is (and an empty program
    /// scope list is still deny-all).
    /// </summary>
    internal static void MergeUrlScopes(HttpOptions options, CapabilityScope? scope)
    {
        if (scope is null || !scope.HasUrlPolicy)
            return;

        var declared = scope.AllowedUrls!;
        if (declared.Count == 0)
        {
            options.AllowedScopes.Clear();
            options.AccessDenied = true;
            return;
        }

        foreach (var url in declared)
            options.CapabilityScopes.Add(url);
    }
}
