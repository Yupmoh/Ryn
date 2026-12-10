using Ryn.Core;

namespace Ryn.Plugins.Autostart;

#pragma warning disable CA1812 // Instantiated by DI
internal sealed class AutostartPlugin : IRynPlugin
#pragma warning restore CA1812
{
    public string Name => "autostart";

    public ValueTask InitializeAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
}
