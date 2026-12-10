using Ryn.Core;
using Ryn.Ipc;

namespace Ryn.Plugins.Http;

public sealed class HttpPlugin : IRynPlugin
{
    private readonly HttpFetchService _service;

    public HttpPlugin(HttpFetchService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        _service = service;
    }

    public string Name => "http";

    public ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        // Resolve the service at startup so a misconfigured policy (deny-all, bad scopes) fails loudly
        // during app start rather than lazily on the first fetch.
        _ = _service;
        return ValueTask.CompletedTask;
    }
}
