using Ryn.Ipc;

namespace Ryn.Plugins.Http;

internal static class HttpCapabilityScopeMerger
{
    /// <summary>
    /// Merges the ryn.json <c>http.urlScope</c> into <see cref="HttpOptions"/>, following the fs.scope
    /// pattern: when <c>ryn.json</c> declares URL scopes they are the maximum allowed set. With no
    /// programmatic scopes the declared ones are used directly; with programmatic scopes they act as a
    /// ceiling — a fetch must match a programmatic scope <em>and</em> a declared one. An empty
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

        if (options.AllowedScopes.Count == 0)
        {
            options.AllowedScopes.AddRange(declared);
            return;
        }

        options.CapabilityScopes.AddRange(declared);
    }
}
