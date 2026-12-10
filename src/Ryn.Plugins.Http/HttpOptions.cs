using System.Net;

namespace Ryn.Plugins.Http;

/// <summary>
/// Per-application policy for the http plugin. Deny-by-default: with no scopes configured, every
/// <c>http.fetch</c> is rejected. Resolved from DI as a singleton, so two windows or hosts in one
/// process can run with independent network policies.
/// </summary>
public sealed class HttpOptions
{
    /// <summary>
    /// URL scopes the page may fetch, as full-URL globs matched against the normalized request URL
    /// (lowercase scheme and host, default port stripped, percent-encoded <c>/</c> and <c>\</c> decoded
    /// and dot segments resolved, query string ignored), e.g. <c>https://api.example.com/v1/**</c> or
    /// <c>https://*.example.com:8443/*</c>. Glob semantics are the framework's: <c>*</c> matches within
    /// one segment (no <c>/</c>), <c>**</c> across segments, and the match is case-insensitive. A
    /// request must match at least one scope. Deny-by-default: an empty list allows nothing (unless
    /// <c>ryn.json</c> declares <c>http.urlScope</c>, which then supplies the scopes). Each redirect hop
    /// is re-checked against these scopes.
    /// </summary>
    public List<string> AllowedScopes { get; set; } = [];

    /// <summary>
    /// URL scopes from <c>ryn.json</c> (<c>http.urlScope</c>) applied as a ceiling on top of
    /// programmatic <see cref="AllowedScopes"/>: a request must satisfy both lists when this one is
    /// non-empty. Filled by <see cref="HttpCapabilityScopeMerger"/>.
    /// </summary>
    internal List<string> CapabilityScopes { get; } = [];

    /// <summary>
    /// Allowed URL schemes. Default <c>https</c> only; plain <c>http</c> is only reachable when
    /// explicitly added here.
    /// </summary>
    public List<string> AllowedSchemes { get; set; } = ["https"];

    /// <summary>
    /// Whether private, loopback, and link-local destinations (resolved IP-level check, not just the
    /// host name) may be contacted. Default false: a host whose DNS resolves to 127.0.0.1, an RFC1918
    /// range, a link-local address, or their IPv6 equivalents is refused — including when the host
    /// name itself looks public. The check runs in the connection callback, so every redirect hop is
    /// covered too. Requests always connect directly: system and environment proxies are never used,
    /// because a proxy resolves the destination itself and would bypass this check.
    /// </summary>
    public bool AllowPrivateNetworks { get; set; }

    /// <summary>Maximum number of redirects followed. Each hop is re-validated (scheme, scope, and
    /// resolved IP). Default 10.</summary>
    public int MaxRedirects { get; set; } = 10;

    /// <summary>
    /// Total time allowed for one fetch: connecting, every redirect hop, and reading the whole
    /// response body. Default 30 seconds; a non-positive value also means 30 seconds.
    /// </summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Maximum size of the outgoing request body, in bytes. Default 10 MiB. Set to 0 to disable the limit.</summary>
    public long MaxRequestBytes { get; set; } = 10L * 1024 * 1024;

    /// <summary>Maximum size of the response body buffered into the result, in bytes. Default 10 MiB. Set to 0 to disable the limit.</summary>
    public long MaxResponseBytes { get; set; } = 10L * 1024 * 1024;

    /// <summary>Set when <c>ryn.json</c> declares an empty <c>http.urlScope</c> — an explicit deny-all
    /// that overrides the programmatic scopes.</summary>
    internal bool AccessDenied { get; set; }

    /// <summary>
    /// Test seam: overrides DNS resolution inside the connection callback so SSRF checks can be
    /// exercised deterministically (e.g. a "public-looking" name resolving to 127.0.0.1). When null the
    /// system resolver is used.
    /// </summary>
    internal Func<string, CancellationToken, ValueTask<IPAddress[]>>? AddressResolver { get; set; }
}
