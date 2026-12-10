using System.Text.Json;
using Ryn.Ipc;

namespace Ryn.Plugins.Http;

/// <summary>
/// JS-callable commands for the http plugin. <c>http.fetch</c> is the whole surface: it takes a URL,
/// an optional method/headers/body, and returns <c>{ status, statusText, url, headers, body }</c>
/// without CORS friction. Non-2xx statuses come back as results, not errors.
/// </summary>
public sealed class HttpCommands
{
    private readonly HttpFetchService _service;

    public HttpCommands(HttpFetchService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        _service = service;
    }

    /// <summary>
    /// Fetches a URL.
    /// <para>Arguments: <c>url</c> (required), <c>method</c> (default GET), <c>headers</c> (object of
    /// name → value strings; browser-forbidden headers are rejected), <c>bodyText</c> or
    /// <c>bodyBase64</c>, and <c>responseType</c> (<c>"text"</c> — the default — or <c>"base64"</c>).</para>
    /// </summary>
    [RynCommand("http.fetch")]
    public ValueTask<JsonElement> Fetch(
        string url,
        JsonElement headers = default,
        string? method = null,
        string? bodyText = null,
        string? bodyBase64 = null,
        string? responseType = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);

        var headerMap = ReadHeaders(headers);
        var request = new FetchRequest(url, method, headerMap, bodyText, bodyBase64, responseType);
        return _service.FetchAsync(request, cancellationToken);
    }

    /// <summary>Reads the optional headers object into a name → value map. Every value must be a string.</summary>
    private static Dictionary<string, string>? ReadHeaders(JsonElement headers)
    {
        if (headers.ValueKind is not JsonValueKind.Object)
            return null;

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in headers.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String)
                throw new ArgumentException($"Header '{property.Name}' must have a string value.");
            map[property.Name] = property.Value.GetString()!;
        }
        return map;
    }
}
