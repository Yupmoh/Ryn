using Ryn.Ipc;

namespace Ryn.Plugins.Http;

/// <summary>
/// Matches request URLs against the configured scope globs. Scopes are full-URL globs
/// (<c>https://api.example.com/v1/**</c>, <c>https://*.example.com:8443/*</c>, <c>https://**</c>)
/// matched with the framework's <see cref="GlobMatcher"/> against a normalized URL: lowercase scheme
/// and host, default ports (http:80 / https:443) stripped, an explicit path always present (empty path
/// becomes <c>/</c>), and the query string included. Host wildcards work because the host segment
/// contains no separator; ports must be written literally in the pattern (or covered by a host-side
/// <c>*</c>, which spans <c>host:port</c>).
/// </summary>
public static class UrlScopeMatcher
{
    /// <summary>True when <paramref name="url"/> matches any scope in <paramref name="scopes"/>.</summary>
    public static bool IsAllowed(IEnumerable<string> scopes, Uri url)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(url);
        var normalized = Normalize(url);
        foreach (var scope in scopes)
        {
            if (string.IsNullOrWhiteSpace(scope))
                continue;
            if (GlobMatcher.IsMatch(scope, normalized, ignoreCase: true))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Normalizes a URL into <c>scheme://host[:port]/path[?query]</c>. IPv6 literal hosts keep their
    /// brackets. The result is the single string a scope glob is matched against.
    /// </summary>
    public static string Normalize(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!url.IsAbsoluteUri)
            throw new ArgumentException("URL scopes require an absolute URL.", nameof(url));

        var scheme = url.Scheme;
        var host = url.IdnHost;
        var isDefaultPort =
            (string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase) && url.Port == 443)
            || (string.Equals(scheme, "http", StringComparison.OrdinalIgnoreCase) && url.Port == 80);
        var hostPart = url.HostNameType == UriHostNameType.IPv6
            ? $"[{host}]"
            : host;
        if (!isDefaultPort && url.Port > 0)
            hostPart += $":{url.Port}";

        var path = url.AbsolutePath;
        if (string.IsNullOrEmpty(path))
            path = "/";
        var query = url.Query; // includes the leading '?' when present
        return $"{scheme}://{hostPart}{path}{query}";
    }
}
