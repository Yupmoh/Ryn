using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Ryn.Core;

namespace Ryn.Plugins.Store;

/// <summary>Record of one store mutation, raised by <see cref="StoreService.Changed"/> and forwarded to
/// the page as the <c>store.change</c> event.</summary>
/// <param name="Store">Store the mutation happened in.</param>
/// <param name="Key">Changed key, or <c>null</c> when the whole store was cleared.</param>
/// <param name="ValueJson">New value as raw JSON text, or <c>null</c> on delete/clear.</param>
public sealed record StoreChange(string Store, string? Key, string? ValueJson);

/// <summary>
/// Persistent, thread-safe JSON key-value storage for one application. Values are arbitrary JSON kept
/// in named store files under a per-user, per-app data directory. Every flush is an atomic
/// temp-file + fsync + rename swap, with the previous file kept as a <c>.bak</c> so a crash between the
/// two renames recovers instead of losing data. A corrupt store file is never silently wiped: it is
/// preserved under a <c>.corrupt-&lt;timestamp&gt;</c> name and the error is surfaced through
/// <see cref="LoadErrors"/> (and, when no backup can recover the data, by throwing on access).
/// </summary>
public sealed partial class StoreService : IDisposable
{
    private readonly StoreOptions _options;
    private readonly string _dataDirectory;
    private readonly ILogger? _logger;
    private readonly Dictionary<string, StoreRecord> _stores = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _loadErrors = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private bool _disposed;

    /// <summary>Raised for every mutation, after the in-memory state has been updated.</summary>
    public event Action<StoreChange>? Changed;

    /// <summary>Creates the service. <paramref name="dataDirectory"/> overrides
    /// <see cref="StoreOptions.DataDirectory"/> (test seam); when both are unset the directory is
    /// derived from <see cref="IRynPaths"/> and the application identifier.</summary>
    public StoreService(
        StoreOptions options,
        IRynPaths? paths = null,
        string? applicationId = null,
        string? dataDirectory = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _logger = logger;
        var directory = dataDirectory ?? options.DataDirectory;
        if (string.IsNullOrWhiteSpace(directory))
        {
            var id = applicationId ?? InferApplicationId();
            var local = paths?.LocalAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(local))
                local = Path.GetTempPath();
            directory = Path.Combine(local, "Ryn", id, "store");
        }
        _dataDirectory = Path.GetFullPath(directory);
        Directory.CreateDirectory(_dataDirectory);
    }

    /// <summary>Directory the store files live in (created on startup).</summary>
    public string DataDirectory => _dataDirectory;

    /// <summary>
    /// One entry per named store whose file failed to load at startup: the store name and a description
    /// of the error, including the path where the corrupt original was preserved. The store file itself
    /// is never deleted or overwritten in that situation.
    /// </summary>
    public IReadOnlyDictionary<string, string> LoadErrors
    {
        get
        {
            lock (_gate)
                return new Dictionary<string, string>(_loadErrors, StringComparer.Ordinal);
        }
    }

    /// <summary>Reads one value as raw JSON text; <c>null</c> when the key is absent.</summary>
    public string? Get(string storeName, string key)
    {
        var store = GetStore(storeName);
        lock (store.Lock)
            return store.Data.TryGetValue(key, out var value) ? value : null;
    }

    /// <summary>Writes one value. Accepts any raw JSON text. Returns once the in-memory state (and the
    /// change event) reflects the write; the debounced file flush lands shortly after.</summary>
    public void Set(string storeName, string key, string valueJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ValidateRawJson(valueJson);
        if (_options.MaxValueBytes > 0 && valueJson.Length > _options.MaxValueBytes)
            throw new InvalidOperationException(
                $"Value is {valueJson.Length} bytes, exceeding the {_options.MaxValueBytes}-byte limit (StoreOptions.MaxValueBytes).");

        var store = GetStore(storeName);
        StoreChange? change;
        lock (store.Lock)
        {
            ThrowIfReadOnly(store);
            var existing = store.Data.TryGetValue(key, out var old) ? old : null;
            if (existing is not null && string.Equals(existing, valueJson, StringComparison.Ordinal))
                return; // no-op: identical value, no dirty state and no change event

            store.Data[key] = valueJson;
            var bytes = Serialize(store.Data);
            if (_options.MaxStoreBytes > 0 && bytes.Length > _options.MaxStoreBytes)
            {
                if (existing is null)
                    store.Data.Remove(key);
                else
                    store.Data[key] = existing;
                throw new InvalidOperationException(
                    $"Writing key '{key}' would make store '{store.StoreName}' {bytes.Length} bytes, exceeding " +
                    $"the configured limit of {_options.MaxStoreBytes} bytes (StoreOptions.MaxStoreBytes).");
            }

            store.PendingBytes = bytes;
            store.Dirty = true;
            change = new StoreChange(store.StoreName, key, valueJson);
        }

        ScheduleFlush(store);
        Changed?.Invoke(change);
    }

    /// <summary>Removes one key. Returns whether it existed.</summary>
    public bool Delete(string storeName, string key)
    {
        var store = GetStore(storeName);
        StoreChange? change;
        lock (store.Lock)
        {
            ThrowIfReadOnly(store);
            if (!store.Data.Remove(key))
                return false;
            store.PendingBytes = Serialize(store.Data);
            store.Dirty = true;
            change = new StoreChange(store.StoreName, key, null);
        }

        ScheduleFlush(store);
        Changed?.Invoke(change);
        return true;
    }

    /// <summary>Whether a key exists in the store.</summary>
    public bool Has(string storeName, string key)
    {
        var store = GetStore(storeName);
        lock (store.Lock)
            return store.Data.ContainsKey(key);
    }

    /// <summary>Sorted key list of a store.</summary>
    public IReadOnlyList<string> Keys(string storeName)
    {
        var store = GetStore(storeName);
        lock (store.Lock)
            return [.. store.Data.Keys.OrderBy(k => k, StringComparer.Ordinal)];
    }

    /// <summary>Removes every key of a store. Raises one <see cref="StoreChange"/> with a null key.</summary>
    public void Clear(string storeName)
    {
        var store = GetStore(storeName);
        StoreChange? change;
        lock (store.Lock)
        {
            ThrowIfReadOnly(store);
            if (store.Data.Count == 0)
                return;
            store.Data.Clear();
            store.PendingBytes = [];
            store.Dirty = true;
            change = new StoreChange(store.StoreName, null, null);
        }

        ScheduleFlush(store);
        Changed?.Invoke(change);
    }

    /// <summary>Flushes a store to disk immediately instead of waiting for the debounce window.</summary>
    public void FlushNow(string storeName)
    {
        var store = GetStore(storeName);
        FlushStore(store);
    }

    /// <summary>Strict store-name check. Rejects empty names, anything over 64 characters, and every
    /// character that could participate in a path traversal; the name is joined directly onto the data
    /// directory, so the file name alone must be safe.</summary>
    public static bool IsValidName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 64)
            return false;
        foreach (var c in name)
        {
            if (!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9') && c is not '_' and not '-')
                return false;
        }
        return true;
    }

    #region Store files

    private StoreRecord GetStore(string storeName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeName);
        if (!IsValidName(storeName))
            throw new ArgumentException(
                $"Invalid store name '{storeName}': names must be 1-64 characters of A-Z, a-z, 0-9, '_' or '-' " +
                "(no path separators or dots, so a store name can never traverse outside the data directory).",
                nameof(storeName));

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_stores.TryGetValue(storeName, out var store))
            {
                store = new StoreRecord(storeName, Path.Combine(_dataDirectory, storeName + ".json"));
                _stores[storeName] = store;
                LoadStore(store);
            }
            return store;
        }
    }

    private void LoadStore(StoreRecord store)
    {
        Dictionary<string, string> data;
        try
        {
            data = ReadStoreFile(store.Path);
        }
        catch (FileNotFoundException)
        {
            // Primary file missing: either a first run or a crash between the two rename steps of a
            // flush — fall back to the backup.
            try
            {
                data = ReadStoreFile(store.BackupPath);
            }
            catch (FileNotFoundException)
            {
                return; // first run: nothing persisted yet
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                RecordLoadError(store, store.BackupPath, ex);
                store.ReadOnly = true;
                return;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            // Corrupt primary: preserve it verbatim under a timestamped name so it is never silently
            // wiped, then recover from the backup when one exists.
            var preserved = PreserveCorruptFile(store.Path);
            RecordLoadError(store, store.Path, ex, preserved);
            try
            {
                data = ReadStoreFile(store.BackupPath);
            }
            catch (FileNotFoundException)
            {
                // No backup either: the only copy of this store's data is corrupt. Keep the store
                // read-only — writes must not overwrite the (preserved) corrupt file and pretend
                // everything is fine.
                store.ReadOnly = true;
                if (_logger is not null)
                    Log.StoreCorruptNoBackup(_logger, store.StoreName, store.LoadError ?? "");
                return;
            }
            catch (Exception ex2) when (ex2 is JsonException or IOException)
            {
                RecordLoadError(store, store.BackupPath, ex2);
                store.ReadOnly = true;
                return;
            }
        }

        foreach (var kv in data)
            store.Data[kv.Key] = kv.Value;
    }

    private static Dictionary<string, string> ReadStoreFile(string path)
    {
        using var stream = File.OpenRead(path);
        using var doc = JsonDocument.Parse(stream);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException($"Store file '{path}' does not contain a JSON object.");
        var data = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in doc.RootElement.EnumerateObject())
            data[property.Name] = property.Value.GetRawText();
        return data;
    }

    /// <summary>Moves a corrupt store file aside to <c>&lt;name&gt;.json.corrupt-&lt;UtcTicks&gt;</c> and
    /// returns the new path.</summary>
    private static string PreserveCorruptFile(string path)
    {
        var preserved = $"{path}.corrupt-{DateTimeOffset.UtcNow.UtcTicks}";
        try
        {
            File.Move(path, preserved, overwrite: false);
            return preserved;
        }
        catch (IOException)
        {
            // Extremely unlikely collision or a locked file: leave the original untouched and let the
            // caller's error surface the situation rather than deleting anything.
            return path;
        }
    }

    private void RecordLoadError(StoreRecord store, string path, Exception error, string? preservedPath = null)
    {
        var message = preservedPath is null
            ? $"Failed to read store file '{path}': {error.Message}"
            : $"Store file '{path}' was corrupt; the original is preserved at '{preservedPath}'. {error.Message}";
        store.LoadError = message;
        lock (_gate)
            _loadErrors[store.StoreName] = message;
    }

    #endregion

    #region Persistence

    /// <summary>Serializes the store map. Keys are written sorted for a stable, diffable file; values
    /// are the stored raw JSON texts, spliced in verbatim.</summary>
    internal static byte[] Serialize(IReadOnlyDictionary<string, string> data)
    {
        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var kv in data.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                writer.WritePropertyName(kv.Key);
                writer.WriteRawValue(kv.Value, skipInputValidation: true);
            }
            writer.WriteEndObject();
            writer.Flush();
        }
        return buffer.ToArray();
    }

    private void ScheduleFlush(StoreRecord store)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            store.EnsureTimer(_options.FlushDebounce, FlushTimerCallback);
        }
    }

    private void FlushTimerCallback(object? state)
    {
        if (state is not StoreRecord store)
            return;
        FlushStore(store, rescheduleOnError: true);
    }

    private void FlushStore(StoreRecord store, bool rescheduleOnError = false)
    {
        try
        {
            WriteStore(store);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (_logger is not null)
                Log.FlushFailed(_logger, store.StoreName, ex);
            if (rescheduleOnError)
            {
                lock (_gate)
                {
                    if (!_disposed)
                        store.EnsureTimer(_options.FlushDebounce, FlushTimerCallback);
                }
            }
        }
    }

    /// <summary>
    /// Atomic store-file replace. Writes the pending bytes to a temp file in the same directory, fsyncs
    /// it, then moves the current file to <c>.bak</c> and the temp file into place. Each move is a
    /// single rename, and the <c>.bak</c> step means a crash between the two renames is recoverable at
    /// load time instead of losing the store.
    /// </summary>
    private static void WriteStore(StoreRecord store)
    {
        byte[] bytes;
        lock (store.Lock)
        {
            if (!store.Dirty || store.PendingBytes is null)
                return;
            bytes = store.PendingBytes;
        }

        var tempPath = store.Path + ".tmp";
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                // Fsync before renaming so a power loss cannot leave the renamed file with empty or
                // partial content.
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(store.Path))
                File.Move(store.Path, store.BackupPath, overwrite: true);
            File.Move(tempPath, store.Path, overwrite: false);

            lock (store.Lock)
            {
                store.PendingBytes = null;
                store.Dirty = false;
            }
        }
        catch
        {
            // Mark dirty again (with the still-current in-memory content) so a later flush retries, and
            // do not leave the temp file accumulating.
            try { File.Delete(tempPath); }
            catch (IOException) { }
            lock (store.Lock)
            {
                store.PendingBytes = Serialize(store.Data);
                store.Dirty = true;
            }
            throw;
        }
    }

    #endregion

    private static void ThrowIfReadOnly(StoreRecord store)
    {
        if (store.ReadOnly)
            throw new InvalidOperationException(
                $"Store '{store.StoreName}' could not be loaded from disk ({store.LoadError}) and refuses " +
                "writes so the preserved corrupt file is never silently overwritten. Delete or repair the " +
                "file and restart the app to use this store again.");
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Error, Message =
            "Ryn store '{Store}': {Error}")]
        public static partial void StoreCorruptNoBackup(ILogger logger, string store, string error);

        [LoggerMessage(Level = LogLevel.Error, Message =
            "Ryn store '{Store}': flush failed; the data stays in memory and will be retried")]
        public static partial void FlushFailed(ILogger logger, string store, Exception error);
    }

    private static string InferApplicationId()
    {
        var name = Assembly.GetEntryAssembly()?.GetName().Name;
        return string.IsNullOrWhiteSpace(name) ? "app" : name;
    }

    private static void ValidateRawJson(string valueJson)
    {
        try
        {
            using var _ = JsonDocument.Parse(valueJson);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException("Store values must be valid JSON.", ex);
        }
    }

    public void Dispose()
    {
        StoreRecord[] stores;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            stores = [.. _stores.Values];
        }

        foreach (var store in stores)
        {
            store.Dispose();
            try
            {
                WriteStore(store);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (_logger is not null)
                    Log.FlushFailed(_logger, store.StoreName, ex);
            }
        }
    }

    /// <summary>One named store: in-memory map plus its persistence state. All mutations happen under
    /// <see cref="Lock"/>, so concurrent windows and the timer thread serialize cleanly.</summary>
    private sealed class StoreRecord(string storeName, string path) : IDisposable
    {
        public readonly string StoreName = storeName;
        public readonly string Path = path;
        public readonly string BackupPath = path + ".bak";
        public readonly object Lock = new();
        public readonly Dictionary<string, string> Data = new(StringComparer.Ordinal);
        public bool Dirty;
        public byte[]? PendingBytes;
        public bool ReadOnly;
        public string? LoadError;
        private System.Threading.Timer? _timer;

        public void EnsureTimer(TimeSpan debounce, TimerCallback callback)
        {
            _timer?.Dispose();
            _timer = new System.Threading.Timer(callback, this, debounce, Timeout.InfiniteTimeSpan);
        }

        public void Dispose()
        {
            _timer?.Dispose();
            _timer = null;
        }
    }
}
