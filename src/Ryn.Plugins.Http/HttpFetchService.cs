using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Ryn.Plugins.Http;

/// <summary>One fetch as received from the page.</summary>
/// <param name="Url">Absolute http(s) URL. URLs with embedded credentials (<c>user:pass@</c>) are rejected.</param>
/// <param name="Method">HTTP method; defaults to GET.</param>
/// <param name="Headers">Request headers as name → value pairs (validated against the forbidden list).</param>
/// <param name="BodyText">Text body (UTF-8 encoded). Mutually exclusive with <paramref name="BodyBase64"/>.</param>
/// <param name="BodyBase64">Binary body (base64). Mutually exclusive with <paramref name="BodyText"/>.</param>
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
/// connected to, on every hop; proxies are never used), request/response size caps, and one deadline
/// covering the whole fetch. No cookie jar exists — the handler has cookies disabled, so responses'
/// Set-Cookie is ignored and never replayed.
/// </summary>
public sealed class HttpFetchService : IDisposable
{
    /// <summary>
    /// <c>User-Agent</c> sent when the page sets none: a fixed product token. Many public APIs (GitHub's
    /// included) reject requests without one, and a constant value reveals neither the app nor the
    /// framework version. A page-supplied <c>User-Agent</c> header replaces it.
    /// </summary>
    internal const string DefaultUserAgent = "Ryn.Http/1.0";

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
    private readonly TimeSpan _timeout;
    private readonly SocketsHttpHandler _handler;
    private readonly HttpClient _client;
    private bool _disposed;

    public HttpFetchService(HttpOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _timeout = options.Timeout > TimeSpan.Zero ? options.Timeout : TimeSpan.FromSeconds(30);

        // Cookies off: the webview's cookie jar is never shared, and responses cannot seed one.
        // Auto-redirect off: every Location hop is re-validated in FetchAsync before it is followed.
        // Proxy off: a system or environment proxy resolves and connects to the destination itself, so
        // the resolved-IP SSRF guard in ConnectAsync would only ever see the proxy's address.
        _handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectCallback = ConnectAsync,
        };
        // HttpClient.Timeout stops counting once the response headers arrive, so it cannot bound the
        // body read or a redirect chain; FetchAsync enforces one deadline over the whole fetch instead.
        _client = new HttpClient(_handler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

        _client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
    }

    /// <summary>Executes a fetch and returns the result as a JSON element:
    /// <c>{ "status", "statusText", "url", "headers": [{"name","value"}], "body": {"text"|"base64"} }</c>.
    /// Non-2xx statuses are returned as results, not thrown — matching fetch semantics. Throws
    /// <see cref="TimeoutException"/> when <see cref="HttpOptions.Timeout"/> elapses.</summary>
    public async ValueTask<JsonElement> FetchAsync(FetchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var method = (request.Method ?? "GET").ToUpperInvariant();
        if (!AllowedMethods.Contains(method))
            throw new ArgumentException($"Method '{method}' is not allowed. Permitted: GET, POST, PUT, PATCH, DELETE, HEAD, OPTIONS.");

        var asBase64 = ParseResponseType(request.ResponseType);
        var body = PrepareBody(request, method);
        var headers = PrepareHeaders(request.Headers);
        var url = ValidateUrl(request.Url);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);
        try
        {
            return await SendFollowingRedirectsAsync(url, method, headers, body, asBase64, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"http.fetch to '{UrlScopeMatcher.Normalize(url)}' timed out after {_timeout.TotalSeconds:0.#}s (HttpOptions.Timeout).");
        }
    }

    private async ValueTask<JsonElement> SendFollowingRedirectsAsync(
        Uri current, string method, Dictionary<string, string> headers, byte[]? body, bool asBase64, CancellationToken cancellationToken)
    {
        for (var redirects = 0; ; redirects++)
        {
            Uri next;
            HttpStatusCode status;
            using (var httpRequest = CreateRequest(method, current, headers, body))
            using (var response = await _client.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false))
            {
                if (!IsRedirect(response.StatusCode) || response.Headers.Location is not { } location)
                {
                    // HEAD, 204 and 304 responses never carry a body, whatever their Content-Length says
                    // about the resource, so they are not held to MaxResponseBytes.
                    var bytes = method == "HEAD" || response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotModified
                        ? []
                        : await ReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
                    return BuildResult(response, current, bytes, asBase64);
                }

                if (redirects >= _options.MaxRedirects)
                    throw new HttpRequestException(
                        $"Redirect limit of {_options.MaxRedirects} exceeded at '{UrlScopeMatcher.Normalize(current)}'.");
                next = new Uri(current, location);
                status = response.StatusCode;
            }

            // Every redirect hop is re-checked against the scheme allowlist and the URL scopes
            // (the resolved-IP SSRF check happens again inside the connection callback).
            ValidateUri(next);

            // Cross-origin hops drop credentials; the method/body rewrite follows the fetch spec.
            if (!SameOrigin(current, next))
                headers.Remove("Authorization");
            if (RedirectBecomesGet(status, method))
            {
                method = "GET";
                body = null;
            }
            current = next;
        }
    }

    /// <summary>Builds one hop's request. Content-* headers ride on the body; without a body there is
    /// nothing for them to describe, so they are dropped (a GET carrying Content-Type is harmless in a
    /// browser too).</summary>
    private static HttpRequestMessage CreateRequest(string method, Uri url, Dictionary<string, string> headers, byte[]? body)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        try
        {
            if (body is not null)
                request.Content = new ByteArrayContent(body);
            foreach (var (name, value) in headers)
            {
                if (!request.Headers.TryAddWithoutValidation(name, value))
                    request.Content?.Headers.TryAddWithoutValidation(name, value);
            }
            return request;
        }
        catch
        {
            request.Dispose();
            throw;
        }
    }

    #region Validation

    /// <summary>Parses and validates a URL against the scheme allowlist and the URL scopes.
    /// Deny-by-default: no scopes configured means nothing is reachable.</summary>
    internal Uri ValidateUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            throw new ArgumentException($"'{url}' is not an absolute http or https URL.");
        ValidateUri(uri);
        return uri;
    }

    /// <summary>Validates a request URL or a redirect hop. The parsed <see cref="Uri"/> itself is checked
    /// (never a string round-trip of it), so the URL that is validated is exactly the one requested.</summary>
    private void ValidateUri(Uri uri)
    {
        if (_options.AccessDenied)
            throw new UnauthorizedAccessException(
                "http.fetch is denied by capability policy: ryn.json declares an empty 'http.urlScope' (deny-all).");

        if (uri.Scheme is not ("http" or "https"))
            throw new ArgumentException($"'{uri.Scheme}:' URLs are not supported; http.fetch only fetches http and https URLs.");

        // Same rule as the browser's fetch(): credentials never ride in the URL, where they are easy to
        // confuse with the host (https://allowed.example@evil.example/) and end up in logs.
        if (uri.UserInfo.Length > 0)
            throw new ArgumentException("URLs with embedded credentials are not allowed; send an Authorization header instead.");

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
    }

    private static bool IsRedirect(HttpStatusCode status) =>
        status is HttpStatusCode.Moved
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    /// <summary>Fetch-spec redirect rewrite: 301/302 turn a POST into a GET, 303 turns anything but
    /// GET/HEAD into a GET; 307/308 always keep the method and body.</summary>
    private static bool RedirectBecomesGet(HttpStatusCode status, string method) =>
        (status is HttpStatusCode.Moved or HttpStatusCode.Found && method == "POST")
        || (status == HttpStatusCode.SeeOther && method is not ("GET" or "HEAD"));

    private static bool SameOrigin(Uri a, Uri b) =>
        a.Scheme.Equals(b.Scheme, StringComparison.OrdinalIgnoreCase)
        && a.IdnHost.Equals(b.IdnHost, StringComparison.OrdinalIgnoreCase)
        && a.Port == b.Port;

    private static bool ParseResponseType(string? responseType)
    {
        if (responseType is null || responseType.Equals("text", StringComparison.OrdinalIgnoreCase))
            return false;
        if (responseType.Equals("base64", StringComparison.OrdinalIgnoreCase))
            return true;
        throw new ArgumentException($"responseType '{responseType}' is not supported; use \"text\" or \"base64\".");
    }

    /// <summary>Decodes and caps the outgoing request body before anything is sent.</summary>
    private byte[]? PrepareBody(FetchRequest request, string method)
    {
        if (request.BodyText is null && request.BodyBase64 is null)
            return null;

        if (request.BodyText is not null && request.BodyBase64 is not null)
            throw new ArgumentException("Pass either bodyText or bodyBase64, not both.");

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

    /// <summary>Validates user-supplied headers — well-formed names and values, nothing on the forbidden
    /// list — and returns a mutable copy (redirects may drop <c>Authorization</c> from it).</summary>
    private static Dictionary<string, string> PrepareHeaders(IReadOnlyDictionary<string, string>? headers)
    {
        var prepared = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (headers is null)
            return prepared;

        foreach (var (name, value) in headers)
        {
            ArgumentNullException.ThrowIfNull(value);
            if (!IsToken(name))
                throw new ArgumentException($"'{name}' is not a valid HTTP header name.");
            if (value.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
                throw new ArgumentException($"The value of header '{name}' contains a line break or NUL character.");
            if (ForbiddenHeaders.Contains(name)
                || name.StartsWith("Sec-", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Header '{name}' may not be set from the page (forbidden header).");
            }
            prepared[name] = value;
        }
        return prepared;
    }

    /// <summary>RFC 9110 token: visible ASCII except the separator characters.</summary>
    private static bool IsToken(string name)
    {
        if (string.IsNullOrEmpty(name))
            return false;
        foreach (var c in name)
        {
            if (c <= ' ' || c >= '\x7F' || "\"(),/:;<=>?@[\\]{}".Contains(c, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    #endregion

    #region Connection (SSRF guard)

    /// <summary>
    /// Connection callback: resolves the host here so the SSRF guard sees the addresses the connection
    /// will actually use — not just the host name — and connects to those checked addresses directly,
    /// so DNS cannot answer differently between the check and the connect. Runs for the initial request
    /// <em>and</em> every redirect hop that needs a new connection.
    /// </summary>
    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;

        var addresses = await ResolveAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        if (addresses.Length == 0)
            throw new HttpRequestException($"'{host}' could not be resolved to any address.");

        if (!_options.AllowPrivateNetworks)
        {
            foreach (var address in addresses)
            {
                if (PrivateNetworkGuard.IsPrivate(address))
                    throw new HttpRequestException(
                        $"Blocked: '{host}' resolves to private/loopback/link-local address {address} (SSRF guard). " +
                        "Set HttpOptions.AllowPrivateNetworks to allow local destinations.");
            }
        }

        // Every answer passed the guard: try them in resolver order (an unreachable IPv6 answer must not
        // fail a host that is reachable over IPv4).
        SocketException? lastError = null;
        foreach (var address in addresses)
        {
            var target = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            // CA2000 is a false positive here: on success the socket's ownership transfers to the returned
            // NetworkStream (ownsSocket: true); on failure it is disposed in the catch blocks below.
#pragma warning disable CA2000
            var socket = new Socket(target.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
#pragma warning restore CA2000
            try
            {
                await socket.ConnectAsync(new IPEndPoint(target, port), cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException ex)
            {
                socket.Dispose();
                lastError = ex;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw lastError!;
    }

    private async ValueTask<IPAddress[]> ResolveAddressesAsync(string host, CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(host, out var literal))
            return [literal];

        if (_options.AddressResolver is { } resolver)
            return await resolver(host, cancellationToken).ConfigureAwait(false);

        return await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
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

    private static JsonElement BuildResult(HttpResponseMessage response, Uri url, byte[] body, bool asBase64)
    {
        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("status", (int)response.StatusCode);
            writer.WriteString("statusText", response.ReasonPhrase ?? string.Empty);
            writer.WriteString("url", url.AbsoluteUri);

            writer.WriteStartArray("headers");
            foreach (var header in EnumerateHeaders(response))
            {
                // No cookie jar: never hand Set-Cookie back to the page.
                if (header.Name.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase)
                    || header.Name.Equals("Set-Cookie2", StringComparison.OrdinalIgnoreCase))
                    continue;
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
        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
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
