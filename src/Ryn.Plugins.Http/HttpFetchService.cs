using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Ryn.Plugins.Http;

/// <summary>One fetch as received from the page.</summary>
/// <param name="Url">Absolute http(s) URL.</param>
/// <param name="Method">HTTP method; defaults to GET.</param>
/// <param name="Headers">Request headers as name → value pairs (validated against the forbidden list).</param>
/// <param name="BodyText">Text body (UTF-8 encoded).</param>
/// <param name="BodyBase64">Binary body (base64).</param>
/// <param name="ResponseType">"text" (default) or "base64" for the returned body.</param>
public sealed record FetchRequest(
    string Url,
    string? Method = null,
    IReadOnlyDictionary<string, string>? Headers = null,
    string? BodyText = null,
    string? BodyBase64 = null,
    string? ResponseType = null);

/// <summary>
/// Executes <c>http.fetch</c> requests under the app's <see cref="HttpOptions"/> policy:
/// scheme allowlist, deny-by-default URL scopes re-checked on every redirect hop, an IP-level SSRF
/// guard enforced inside the connection callback (so the check applies to the address actually
/// resolved, on every hop), request/response size caps, and a timeout. No cookie jar exists — the
/// handler has cookies disabled, so responses' Set-Cookie is ignored and never replayed.
/// </summary>
public sealed class HttpFetchService : IDisposable
{
    /// <summary>Headers the page may never set, mirroring the browser's forbidden-header list.</summary>
    private static readonly HashSet<string> ForbiddenHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "host", "connection", "content-length", "date", "expect", "keep-alive", "transfer-encoding",
        "upgrade", "te", "trailer", "proxy-connection", "proxy-authenticate", "proxy-authorization",
        "cookie", "cookie2", "set-cookie", "origin", "referer", "via", "dnt",
        "accept-charset", "accept-encoding",
        "access-control-request-headers", "access-control-request-method",
    };

    private static readonly HashSet<string> AllowedMethods = new(StringComparer.Ordinal)
    { "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS" };

    private const int ReadChunkSize = 64 * 1024;

    private readonly HttpOptions _options;
    private readonly SocketsHttpHandler _handler;
    private readonly HttpClient _client;
    private bool _disposed;

    public HttpFetchService(HttpOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;

        // Cookies off: the webview's cookie jar is never shared, and responses cannot seed one.
        // Auto-redirect off: every Location hop is re-validated in FetchAsync before it is followed.
        _handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectCallback = ConnectAsync,
        };
        _client = new HttpClient(_handler, disposeHandler: false)
        {
            Timeout = options.Timeout > TimeSpan.Zero ? options.Timeout : TimeSpan.FromSeconds(30),
        };

        _client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Ryn.Http/1.0");
    }

    /// <summary>Executes a fetch and returns the result as a JSON element:
    /// <c>{ "status", "statusText", "url", "headers": [{"name","value"}], "body": {"text"|"base64"} }</c>.
    /// Non-2xx statuses are returned as results, not thrown — matching fetch semantics.</summary>
    // A default User-Agent: many public APIs (GitHub included) reject requests without one. The page
    // can still override it per request.

    public async ValueTask<JsonElement> FetchAsync(FetchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var method = (request.Method ?? "GET").ToUpperInvariant();
        if (!AllowedMethods.Contains(method))
            throw new ArgumentException($"Method '{method}' is not allowed. Permitted: GET, POST, PUT, PATCH, DELETE, HEAD, OPTIONS.");

        var body = PrepareBody(request, method);
        var contentType = GetContentType(request.Headers);
        var headers = PrepareHeaders(request.Headers);

        var current = ValidateUrl(request.Url);
        var redirects = 0;
        while (true)
        {
            using var httpRequest = new HttpRequestMessage(new HttpMethod(method), current);
            foreach (var (name, value) in headers)
                httpRequest.Headers.TryAddWithoutValidation(name, value);

            if (body is not null)
            {
                var content = new ByteArrayContent(body);
                if (contentType is not null)
                    content.Headers.TryAddWithoutValidation("Content-Type", contentType);
                httpRequest.Content = content;
            }

            HttpResponseMessage response;
            try
            {
                response = await _client.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
                throw;
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"http.fetch to '{current}' timed out after {_client.Timeout.TotalSeconds:0.#}s (HttpOptions.Timeout).");
            }
            using (response)
            {
                if (IsRedirect(response.StatusCode) && response.Headers.Location is { } location)
                {
                    redirects++;
                    if (redirects > _options.MaxRedirects)
                        throw new HttpRequestException(
                            $"Redirect limit of {_options.MaxRedirects} exceeded while fetching '{request.Url}'.");

                    var next = new Uri(current, location);
                    // Every redirect hop is re-checked against the scheme allowlist and the URL scopes
                    // (the resolved-IP SSRF check happens again inside the connection callback).
                    ValidateUrl(next.ToString());

                    // Cross-origin hops drop credentials and, for the classic 301/302/303 statuses,
                    // collapse the method to GET (browser behavior).
                    if (!SameOrigin(current, next))
                        headers.Remove("Authorization");
                    if (method is "POST" or "PUT" or "PATCH" or "DELETE" &&
                        response.StatusCode is System.Net.HttpStatusCode.Moved
                            or System.Net.HttpStatusCode.Found
                            or System.Net.HttpStatusCode.SeeOther)
                    {
                        method = "GET";
                        body = null;
                        contentType = null;
                    }

                    current = next;
                    continue;
                }

                var bytes = await ReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
                return BuildResult(response.StatusCode, response.ReasonPhrase, current, response, bytes, request.ResponseType);
            }
        }
    }

    #region Validation

    /// <summary>Validates a URL (or a redirect hop) against the scheme allowlist and the URL scopes.
    /// Deny-by-default: no scopes configured means nothing is reachable.</summary>
    internal Uri ValidateUrl(string url)
    {
        if (_options.AccessDenied)
            throw new UnauthorizedAccessException(
                "http.fetch is denied by capability policy: ryn.json declares an empty 'http.urlScope' (deny-all).");

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
            throw new ArgumentException($"'{url}' is not an absolute http or https URL.");

        if (!_options.AllowedSchemes.Contains(uri.Scheme, StringComparer.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException(
                $"Scheme '{uri.Scheme}' is not in HttpOptions.AllowedSchemes ([{string.Join(", ", _options.AllowedSchemes)}]). " +
                "Plain http is only reachable when explicitly allowed.");

        if (_options.AllowedScopes.Count == 0)
            throw new UnauthorizedAccessException(
                "http.fetch is denied: the http plugin is deny-by-default and no URL scopes are configured " +
                "(HttpOptions.AllowedScopes and/or ryn.json 'http.urlScope').");

        if (!UrlScopeMatcher.IsAllowed(_options.AllowedScopes, uri))
            throw new UnauthorizedAccessException($"URL '{UrlScopeMatcher.Normalize(uri)}' is not within any configured URL scope.");

        if (_options.CapabilityScopes.Count > 0 && !UrlScopeMatcher.IsAllowed(_options.CapabilityScopes, uri))
            throw new UnauthorizedAccessException($"URL '{UrlScopeMatcher.Normalize(uri)}' is not within the ryn.json 'http.urlScope' scopes.");

        return uri;
    }

    private static bool IsRedirect(HttpStatusCode status) =>
        status is HttpStatusCode.Moved
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static bool SameOrigin(Uri a, Uri b) =>
        a.Scheme.Equals(b.Scheme, StringComparison.OrdinalIgnoreCase)
        && a.IdnHost.Equals(b.IdnHost, StringComparison.OrdinalIgnoreCase)
        && a.Port == b.Port;

    /// <summary>Decodes and caps the outgoing request body before anything is sent.</summary>
    private byte[]? PrepareBody(FetchRequest request, string method)
    {
        if (request.BodyText is null && request.BodyBase64 is null)
            return null;

        if (method is "GET" or "HEAD")
            throw new ArgumentException($"Method {method} cannot carry a request body.");

        byte[] bytes;
        if (request.BodyBase64 is not null)
        {
            try
            {
                bytes = Convert.FromBase64String(request.BodyBase64);
            }
            catch (FormatException ex)
            {
                throw new ArgumentException("bodyBase64 is not valid base64.", ex);
            }
        }
        else
        {
            bytes = Encoding.UTF8.GetBytes(request.BodyText!);
        }

        if (_options.MaxRequestBytes > 0 && bytes.Length > _options.MaxRequestBytes)
            throw new ArgumentException(
                $"Request body is {bytes.Length} bytes, exceeding the {_options.MaxRequestBytes}-byte limit (HttpOptions.MaxRequestBytes).");
        return bytes;
    }

    private static string? GetContentType(IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null)
            return null;
        foreach (var (name, value) in headers)
        {
            if (name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                return value;
        }
        return null;
    }

    /// <summary>Validates user-supplied headers against the forbidden list and returns a mutable copy
    /// (minus Content-Type, which rides on the content).</summary>
    private static Dictionary<string, string> PrepareHeaders(IReadOnlyDictionary<string, string>? headers)
    {
        var prepared = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (headers is null)
            return prepared;

        foreach (var (name, value) in headers)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            var trimmed = name.Trim();
            if (ForbiddenHeaders.Contains(trimmed)
                || trimmed.StartsWith("Sec-", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Header '{trimmed}' may not be set from the page (forbidden header).");
            }
            if (trimmed.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                continue; // applied to the content instead
            prepared[trimmed] = value;
        }
        return prepared;
    }

    #endregion

    #region Connection (SSRF guard)

    /// <summary>
    /// Connection callback: resolves the host here so the SSRF guard sees the addresses the connection
    /// will actually use — not just the host name — and pins the connection to the first permitted
    /// address. Runs for the initial request <em>and</em> every redirect hop, because each hop opens a
    /// fresh connection through this callback.
    /// </summary>
    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;

        var addresses = await ResolveAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        if (addresses.Length == 0)
            throw new HttpRequestException($"'{host}' could not be resolved to any address.");

        if (!_options.AllowPrivateNetworks && PrivateNetworkGuard.AnyPrivate(addresses))
        {
            var offender = addresses.First(PrivateNetworkGuard.IsPrivate);
            throw new HttpRequestException(
                $"Blocked: '{host}' resolves to private/loopback/link-local address {offender} (SSRF guard). " +
                "Set HttpOptions.AllowPrivateNetworks to allow local destinations.");
        }

        var chosen = _options.AllowPrivateNetworks
            ? addresses[0]
            : addresses.First(a => !PrivateNetworkGuard.IsPrivate(a));
        // CA2000 is a false positive here: on success the socket's ownership transfers to the returned
        // NetworkStream (ownsSocket: true); on failure it is disposed in the catch below.
#pragma warning disable CA2000
        var socket = new Socket(chosen.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
#pragma warning restore CA2000
        try
        {
            await socket.ConnectAsync(new IPEndPoint(chosen, port), cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async ValueTask<IPAddress[]> ResolveAddressesAsync(string host, CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(host, out var literal))
            return [literal];

        if (_options.AddressResolver is { } resolver)
            return await resolver(host, cancellationToken).ConfigureAwait(false);

        var resolved = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        return resolved;
    }

    #endregion

    #region Response handling

    /// <summary>Reads the body under the response size cap (Content-Length is checked up front; the
    /// streamed copy is capped too, since a lying Content-Length must not help).</summary>
    private async ValueTask<byte[]> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var max = _options.MaxResponseBytes;
        if (response.Content.Headers.ContentLength is { } declared && max > 0 && declared > max)
            throw new HttpRequestException(
                $"Response body declares {declared} bytes, exceeding the {max}-byte limit (HttpOptions.MaxResponseBytes).");

        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = new MemoryStream();
        var chunk = new byte[ReadChunkSize];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (max > 0 && total > max)
                throw new HttpRequestException($"Response body exceeds the {max}-byte limit (HttpOptions.MaxResponseBytes).");
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
        return buffer.ToArray();
    }

    private static JsonElement BuildResult(
        HttpStatusCode status,
        string? reasonPhrase,
        Uri url,
        HttpResponseMessage response,
        byte[] body,
        string? responseType)
    {
        var asBase64 = string.Equals(responseType, "base64", StringComparison.OrdinalIgnoreCase);

        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("status", (int)status);
            writer.WriteString("statusText", reasonPhrase ?? string.Empty);
            writer.WriteString("url", url.ToString());

            writer.WriteStartArray("headers");
            foreach (var header in EnumerateHeaders(response))
            {
                if (header.Name is "Set-Cookie" or "Set-Cookie2")
                    continue; // no cookie jar: never hand Set-Cookie back to the page
                writer.WriteStartObject();
                writer.WriteString("name", header.Name);
                writer.WriteString("value", header.Value);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WritePropertyName("body");
            writer.WriteStartObject();
            if (asBase64)
                writer.WriteString("base64", Convert.ToBase64String(body));
            else
                writer.WriteString("text", Encoding.UTF8.GetString(body));
            writer.WriteEndObject();

            writer.WriteEndObject();
            writer.Flush();
        }
        return JsonDocument.Parse(buffer.ToArray()).RootElement.Clone();
    }

    private static IEnumerable<(string Name, string Value)> EnumerateHeaders(HttpResponseMessage response)
    {
        foreach (var header in response.Headers)
        {
            foreach (var value in header.Value)
                yield return (header.Key, value);
        }
        foreach (var header in response.Content.Headers)
        {
            foreach (var value in header.Value)
                yield return (header.Key, value);
        }
    }

    #endregion

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _client.Dispose();
        _handler.Dispose();
    }
}
