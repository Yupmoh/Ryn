using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Ryn.Core;

namespace Ryn.Plugins.Store;

/// <summary>
/// Forwards store mutations to the main window's page as the <c>store.change</c> event:
/// <c>window.__ryn.on('store.change', change =&gt; ...)</c> where the payload is
/// <c>{ "store": "&lt;name&gt;", "key": "&lt;key&gt; | null", "value": &lt;json&gt; | null }</c>
/// (<c>key</c>/<c>value</c> are null on delete/clear).
/// </summary>
public sealed class StorePlugin(IServiceProvider services) : IRynPlugin
{
    private readonly IServiceProvider _services = services ?? throw new ArgumentNullException(nameof(services));

    public string Name => "store";

    public ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        var store = _services.GetRequiredService<StoreService>();
        var webView = _services.GetService<IRynWebView>();
        if (webView is not null)
            store.Changed += change => Emit(webView, change);
        return ValueTask.CompletedTask;
    }

    private static void Emit(IRynWebView webView, StoreChange change)
    {
        try
        {
            webView.EmitEvent("store.change", BuildChangePayload(change));
        }
        catch (InvalidOperationException)
        {
            // No page to notify: host code wrote before the webview exists or after it was torn down
            // (ObjectDisposedException is an InvalidOperationException). The write itself has already
            // succeeded, so it must not surface as a failure of StoreService.Set.
        }
    }

    private static string BuildChangePayload(StoreChange change)
    {
        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("store", change.Store);
            if (change.Key is null)
                writer.WriteNull("key");
            else
                writer.WriteString("key", change.Key);
            writer.WritePropertyName("value");
            if (change.ValueJson is null)
                writer.WriteNullValue();
            else
                writer.WriteRawValue(change.ValueJson, skipInputValidation: true);
            writer.WriteEndObject();
            writer.Flush();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}
