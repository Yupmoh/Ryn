using Ryn.Core;

namespace Ryn.Plugins.Http;

public sealed class HttpPlugin : IRynPlugin
{
    public string Name => "http";

    public ValueTask InitializeAsync(CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;
}
