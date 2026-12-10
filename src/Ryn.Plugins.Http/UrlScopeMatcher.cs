using Ryn.Ipc;

namespace Ryn.Plugins.Http;

/// <summary>
/// Matches request URLs against the configured scope globs. Scopes are full-URL globs
/// (<c>https://api.example.com/v1/**</c>, <c>https://*.example.com:8443/*</c>, <c>https://**</c>)
/// matched with the framework's <see cref="GlobMatcher"/> against a normalized URL: lowercase scheme
/// and host, default ports (http:80 / https:443) stripped, and the <em>effective</em> path — the path
/// a server that decodes percent-encoded separators would route (see <see cref="EffectivePath"/>).
/// The query string is not part of the match: it never changes which host or resource is contacted.
/// Host wildcards work because the host segment contains no separator; ports must be written
/// literally in the pattern (or covered by a host-side <c>*</c>, which spans <c>host:port</c>).
/// </summary>
internal static class UrlScopeMatcher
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
    /// Normalizes a URL into <c>scheme://host[:port]/path</c>. IPv6 literal hosts keep their brackets.
    /// The result is the single string a scope glob is matched against.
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

        return $"{scheme}://{hostPart}{EffectivePath(url.AbsolutePath)}";
    }

    /// <summary>
    /// The path as the most permissive server would route it. <see cref="Uri"/> already resolves
    /// <c>.</c>/<c>..</c> segments (including <c>%2e</c> forms) and backslashes, but keeps encoded
    /// separators (<c>%2F</c>, <c>%5C</c>) verbatim — and many servers and reverse proxies decode those
    /// before normalizing, so <c>/v1/a%2F..%2F..%2Fadmin</c> reaches <c>/admin</c>. Decoding the
    /// separators and resolving dot segments again means a path-prefix scope is judged against where
    /// the request can actually land.
    /// </summary>
    private static string EffectivePath(string path)
    {
        if (path.Length == 0)
            return "/";
        if (!path.Contains('%', StringComparison.Ordinal))
            return path;

        var decoded = path
            .Replace("%2F", "/", StringComparison.OrdinalIgnoreCase)
            .Replace("%5C", "/", StringComparison.OrdinalIgnoreCase);
        if (decoded.Length == path.Length)
            return path; // no encoded separators: Uri's own normalization already applies

        var output = new List<string>();
        var segments = decoded.Split('/');
        // segments[0] is the empty string before the leading '/'.
        for (var i = 1; i < segments.Length; i++)
        {
            var segment = segments[i];
            var isLast = i == segments.Length - 1;
            if (segment is "." or "..")
            {
                if (segment == ".." && output.Count > 0)
                    output.RemoveAt(output.Count - 1);
                if (isLast)
                    output.Add(string.Empty); // "/a/.." keeps the trailing slash: "/a/" -> "/"
                continue;
            }
            output.Add(segment);
        }
        return "/" + string.Join('/', output);
    }
}
