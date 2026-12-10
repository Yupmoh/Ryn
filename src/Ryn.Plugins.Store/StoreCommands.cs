using System.Text;
using System.Text.Json;
using Ryn.Ipc;

namespace Ryn.Plugins.Store;

/// <summary>
/// JS-callable commands for the store plugin. All values are arbitrary JSON: <c>get</c> returns the
/// stored value verbatim, <c>set</c> stores whatever JSON the page sends. The optional <c>store</c>
/// argument selects a named store; omitting it uses the default store.
/// </summary>
public sealed class StoreCommands
{
    private static readonly JsonElement Null = JsonElement.Parse("null");

    private readonly StoreService _store;
    private readonly StoreOptions _options;

    public StoreCommands(StoreService store, StoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        _store = store;
        _options = options;
    }

    /// <summary>Reads a value, or <c>null</c> when the key does not exist (like <c>localStorage.getItem</c>);
    /// <c>store.has</c> tells a stored <c>null</c> from a missing key.</summary>
    [RynCommand("store.get")]
    public JsonElement Get(string key, string? store = null)
    {
        var value = _store.Get(ResolveStoreName(store), key);
        return value is null ? Null : JsonElement.Parse(value);
    }

    [RynCommand("store.set")]
    public void Set(string key, JsonElement value, string? store = null) =>
        _store.Set(ResolveStoreName(store), key, value.GetRawText());

    /// <summary>Deletes a key. Returns whether it existed.</summary>
    [RynCommand("store.delete")]
    public bool Delete(string key, string? store = null) =>
        _store.Delete(ResolveStoreName(store), key);

    [RynCommand("store.has")]
    public bool Has(string key, string? store = null) =>
        _store.Has(ResolveStoreName(store), key);

    /// <summary>Returns the store's keys, sorted.</summary>
    [RynCommand("store.keys")]
    public JsonElement Keys(string? store = null)
    {
        var keys = _store.Keys(ResolveStoreName(store));
        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var key in keys)
                writer.WriteStringValue(key);
            writer.WriteEndArray();
            writer.Flush();
        }
        return JsonElement.Parse(Encoding.UTF8.GetString(buffer.ToArray()));
    }

    /// <summary>Removes every key of the store. Emits one <c>store.change</c> event with a null key.</summary>
    [RynCommand("store.clear")]
    public void Clear(string? store = null) =>
        _store.Clear(ResolveStoreName(store));

    /// <summary>Flushes the store to disk immediately instead of waiting for the debounce window.</summary>
    [RynCommand("store.flush")]
    public void Flush(string? store = null) =>
        _store.FlushNow(ResolveStoreName(store));

    private string ResolveStoreName(string? store) =>
        string.IsNullOrWhiteSpace(store) ? _options.DefaultStore : store;
}
