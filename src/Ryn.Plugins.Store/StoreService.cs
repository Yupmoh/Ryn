using System.Runtime.InteropServices;
using System.Text;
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
/// in named store files under a private per-user, per-app data directory. Every flush is an atomic
/// temp-file + fsync + replace swap that keeps the previous file as a <c>.bak</c>, and pending writes
/// are flushed when the service is disposed and when the process exits normally. A corrupt store file
/// is never silently wiped: it is preserved under a <c>.corrupt-&lt;timestamp&gt;</c> name and the error
/// is surfaced through <see cref="LoadErrors"/> (and, when no backup can recover the data, by refusing
/// writes).
/// </summary>
public sealed partial class StoreService : IDisposable
{
    // A store file nests every value one level deeper than the value itself, and both the file reader
    // and the change-event bridge parse with System.Text.Json's default depth limit of 64.
    private const int MaxValueDepth = 63;

    // Back-off before retrying a flush that failed (disk full, permissions): long enough not to spin.
    private static readonly TimeSpan FlushRetryDelay = TimeSpan.FromSeconds(5);

    private static readonly string[] ReservedDeviceNames =
    [
        "con", "prn", "aux", "nul",
        "com0", "com1", "com2", "com3", "com4", "com5", "com6", "com7", "com8", "com9",
        "lpt0", "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7", "lpt8", "lpt9",
    ];

    private readonly StoreOptions _options;
    private readonly string _dataDirectory;
    private readonly ILogger? _logger;
    private readonly Dictionary<string, StoreRecord> _stores = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _loadErrors = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private bool _disposed;

    /// <summary>Raised for every mutation, after the in-memory state has been updated.</summary>
    public event Action<StoreChange>? Changed;

    /// <summary>Creates the service. The data directory is <see cref="StoreOptions.DataDirectory"/> when
    /// set; otherwise <c>&lt;LocalAppData&gt;/Ryn/&lt;applicationId&gt;/store</c> from <paramref name="paths"/>
    /// (the platform defaults when null), where a null <paramref name="applicationId"/> falls back to the
    /// framework's per-app id rule (the entry assembly name). The directory is created private to the
    /// current user.</summary>
    public StoreService(
        StoreOptions options,
        IRynPaths? paths = null,
        string? applicationId = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _logger = logger;
        var directory = options.DataDirectory;
        if (string.IsNullOrWhiteSpace(directory))
        {
            var id = string.IsNullOrWhiteSpace(applicationId) ? new RynOptions().AppUniqueId : applicationId;
            if (id is "." or ".." || id.IndexOfAny(['/', '\\']) >= 0 || Path.IsPathRooted(id))
                throw new ArgumentException(
                    $"Application id '{id}' cannot be used as a directory name (no path separators, '.' or '..').",
                    nameof(applicationId));
            directory = Path.Combine((paths ?? new RynPaths()).LocalAppData, "Ryn", id, "store");
        }
        // A relative DataDirectory is anchored to the app directory like every other relative Ryn path, never
        // the launch-dependent current directory.
        _dataDirectory = Path.GetFullPath(directory, AppContext.BaseDirectory);
        CreatePrivateDirectory(_dataDirectory);

        // Debounced writes must not die with the process: apps typically end with app.Run() returning
        // from Main without disposing the service provider, so flush at process exit as well.
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
    }

    /// <summary>Directory the store files live in (created on startup, private to the current user).</summary>
    public string DataDirectory => _dataDirectory;

    /// <summary>
    /// One entry per named store whose file failed to load: the store name and a description of the
    /// error, including the path where a corrupt original was preserved. The store file itself is never
    /// deleted or overwritten in that situation.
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

    /// <summary>Writes one value. Accepts any raw JSON text nested at most 63 levels deep. Returns once
    /// the in-memory state (and the change event) reflects the write; the debounced file flush lands
    /// shortly after.</summary>
    public void Set(string storeName, string key, string valueJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(valueJson);
        var valueBytes = Encoding.UTF8.GetByteCount(valueJson);
        if (_options.MaxValueBytes > 0 && valueBytes > _options.MaxValueBytes)
            throw new InvalidOperationException(
                $"Value is {valueBytes} bytes, exceeding the {_options.MaxValueBytes}-byte limit (StoreOptions.MaxValueBytes).");
        ValidateRawJson(valueJson);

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

            store.MarkDirty(bytes);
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
            store.MarkDirty(Serialize(store.Data));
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
            store.MarkDirty(Serialize(store.Data));
            change = new StoreChange(store.StoreName, null, null);
        }

        ScheduleFlush(store);
        Changed?.Invoke(change);
    }

    /// <summary>Flushes a store to disk immediately instead of waiting for the debounce window.</summary>
    public void FlushNow(string storeName)
    {
        var store = GetStore(storeName);
        WriteStore(store);
    }

    /// <summary>Strict store-name check: 1-64 characters of <c>a-z</c>, <c>0-9</c>, <c>_</c> or <c>-</c>.
    /// The name is joined directly onto the data directory, so the file name alone must be safe:
    /// no separators or dots (no traversal), lowercase only (so two names can never share one file on
    /// a case-insensitive file system), and no Windows device names (<c>con</c>, <c>nul</c>, …).</summary>
    public static bool IsValidName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 64)
            return false;
        foreach (var c in name)
        {
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-'))
                return false;
        }
        return Array.IndexOf(ReservedDeviceNames, name) < 0;
    }

    #region Store files

    private StoreRecord GetStore(string storeName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeName);
        if (!IsValidName(storeName))
            throw new ArgumentException(
                $"Invalid store name '{storeName}': names must be 1-64 characters of a-z, 0-9, '_' or '-' and " +
                "not a reserved device name (no path separators, dots or uppercase, so a store name can never " +
                "traverse outside the data directory or collide with another).",
                nameof(storeName));

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_stores.TryGetValue(storeName, out var store))
            {
                store = new StoreRecord(storeName, Path.Combine(_dataDirectory, storeName + ".json"));
                LoadStore(store);
                _stores[storeName] = store;
            }
            return store;
        }
    }

    /// <summary>
    /// Loads a store file. Only a file that fails to <em>parse</em> is treated as corrupt (moved aside,
    /// recovered from the backup); a file that cannot be <em>read</em> (permissions, a lock held by
    /// another process) is left exactly where it is and the store refuses writes for this session, so
    /// a transient error can never roll the store back to its backup or overwrite it with an empty map.
    /// </summary>
    private void LoadStore(StoreRecord store)
    {
        Dictionary<string, string>? data;
        try
        {
            data = ReadStoreFile(store.Path);
        }
        catch (FileNotFoundException)
        {
            // Primary file missing: a first run, or a crash in the middle of a replace. Use the backup.
            data = TryReadBackup(store);
        }
        catch (JsonException ex)
        {
            var preserved = PreserveCorruptFile(store.Path);
            RecordLoadError(store, store.Path, ex, preserved);
            if (preserved is null)
            {
                // Could not move the corrupt original aside: a later flush would replace it, so the
                // store must not accept writes.
                store.ReadOnly = true;
                return;
            }
            data = TryReadBackup(store);
            if (data is null && !store.ReadOnly)
            {
                // No backup either: the only copy of this store's data is the preserved corrupt file.
                store.ReadOnly = true;
                if (_logger is not null)
                    Log.StoreCorruptNoBackup(_logger, store.StoreName, store.LoadError ?? "");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            RecordLoadError(store, store.Path, ex);
            store.ReadOnly = true;
            return;
        }

        if (data is null)
            return;
        foreach (var kv in data)
            store.Data[kv.Key] = kv.Value;
    }

    /// <summary>Reads the <c>.bak</c> file; <c>null</c> when there is none. A backup that cannot be read
    /// or parsed records a load error and makes the store read-only.</summary>
    private Dictionary<string, string>? TryReadBackup(StoreRecord store)
    {
        try
        {
            return ReadStoreFile(store.BackupPath);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            RecordLoadError(store, store.BackupPath, ex);
            store.ReadOnly = true;
            return null;
        }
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
    /// returns the new path, or <c>null</c> when it could not be moved.</summary>
    private static string? PreserveCorruptFile(string path)
    {
        var preserved = $"{path}.corrupt-{DateTimeOffset.UtcNow.UtcTicks}";
        try
        {
            File.Move(path, preserved, overwrite: false);
            return preserved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void RecordLoadError(StoreRecord store, string path, Exception error, string? preservedPath = null)
    {
        var message = error is JsonException
            ? preservedPath is null
                ? $"Store file '{path}' is corrupt and could not be moved aside; it is left untouched. {error.Message}"
                : $"Store file '{path}' was corrupt; the original is preserved at '{preservedPath}'. {error.Message}"
            : $"Failed to read store file '{path}': {error.Message}";
        // A corrupt primary followed by an unreadable backup reports both.
        message = store.LoadError is null ? message : store.LoadError + " " + message;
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

    /// <summary>Arms the store's flush timer unless one is already pending. The timer is not pushed back
    /// by later writes, so a steady stream of mutations still reaches disk every debounce window.</summary>
    private void ScheduleFlush(StoreRecord store)
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                store.ArmTimer(_options.FlushDebounce, FlushTimerCallback);
                return;
            }
        }

        // A mutation that raced disposal (or the exit flush): persist it now instead of losing it.
        FlushLogged(store);
    }

    private void FlushTimerCallback(object? state)
    {
        var store = (StoreRecord)state!;
        lock (_gate)
        {
            store.TimerFired();
            if (_disposed)
                return; // Dispose flushes every store itself
        }

        if (!FlushLogged(store))
        {
            lock (_gate)
            {
                if (!_disposed)
                    store.ArmTimer(FlushRetryDelay, FlushTimerCallback);
            }
        }
    }

    /// <summary>Flushes a store, logging (not throwing) I/O failures. Returns false when the flush failed.</summary>
    private bool FlushLogged(StoreRecord store)
    {
        try
        {
            WriteStore(store);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (_logger is not null)
                Log.FlushFailed(_logger, store.StoreName, ex);
            return false;
        }
    }

    /// <summary>
    /// Writes the store's current content if it changed since the last successful write. Flushes of one
    /// store are serialized (timer, <see cref="FlushNow"/> and disposal may race), and a mutation that
    /// lands while the file is being written keeps the store dirty, so it is written by the next flush
    /// instead of being marked clean by this one.
    /// </summary>
    private static void WriteStore(StoreRecord store)
    {
        lock (store.FlushLock)
        {
            byte[] bytes;
            long version;
            lock (store.Lock)
            {
                if (store.PendingBytes is not { } pending)
                    return;
                bytes = pending;
                version = store.Version;
            }

            ReplaceFile(store, bytes);

            lock (store.Lock)
            {
                if (store.Version == version)
                    store.PendingBytes = null;
            }
        }
    }

    /// <summary>
    /// Atomic store-file replace: write a private temp file in the same directory and fsync it, then
    /// swap it in with <see cref="File.Replace(string, string, string?, bool)"/>, which keeps the previous
    /// file as <c>.bak</c> (on Unix: hard-link the old file to <c>.bak</c>, then one <c>rename(2)</c>
    /// over it, so the store file always exists). The first write is a plain move. On Unix the directory
    /// is fsynced afterwards so the rename itself survives a power loss.
    /// </summary>
    private static void ReplaceFile(StoreRecord store, byte[] bytes)
    {
        var tempPath = store.Path + ".tmp";
        try
        {
            File.Delete(tempPath); // a leftover from a crash keeps its old permissions; start fresh
            using (var stream = new FileStream(tempPath, PrivateCreateOptions()))
            {
                stream.Write(bytes);
                // Fsync before the swap so a power loss cannot leave the store file empty or partial.
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(store.Path))
                File.Replace(tempPath, store.Path, store.BackupPath, ignoreMetadataErrors: true);
            else
                File.Move(tempPath, store.Path);

            SyncDirectory(Path.GetDirectoryName(store.Path)!);
        }
        catch
        {
            try { File.Delete(tempPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    private static FileStreamOptions PrivateCreateOptions()
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return options;
    }

    private static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            // %LOCALAPPDATA% is already private to the user through its inherited ACL.
            Directory.CreateDirectory(path);
            return;
        }

        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(path, ownerOnly);
        File.SetUnixFileMode(path, ownerOnly); // tighten a directory that already existed
    }

    /// <summary>fsync(2) on the directory so a completed rename is durable (POSIX only persists a
    /// rename once its directory is synced). Best effort: a failure here never fails the flush, because
    /// the data itself is already safely on disk under one of the two names.</summary>
    private static void SyncDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
            return;
        var fd = Open(Encoding.UTF8.GetBytes(directory + "\0"), 0 /* O_RDONLY */);
        if (fd < 0)
            return;
        _ = Fsync(fd);
        _ = Close(fd);
    }

    [DllImport("libc", EntryPoint = "open")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int Open(byte[] path, int flags);

    [DllImport("libc", EntryPoint = "fsync")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int Fsync(int fd);

    [DllImport("libc", EntryPoint = "close")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int Close(int fd);

    #endregion

    private static void ThrowIfReadOnly(StoreRecord store)
    {
        if (store.ReadOnly)
            throw new InvalidOperationException(
                $"Store '{store.StoreName}' could not be loaded from disk ({store.LoadError}) and refuses " +
                "writes so the file on disk is never silently overwritten. Repair or remove the file and " +
                "restart the app to use this store again.");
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

    private static void ValidateRawJson(string valueJson)
    {
        try
        {
            using var _ = JsonDocument.Parse(valueJson, new JsonDocumentOptions { MaxDepth = MaxValueDepth });
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"Store values must be valid JSON nested at most {MaxValueDepth} levels deep.", ex);
        }
    }

    private void OnProcessExit(object? sender, EventArgs e) => Dispose();

    /// <summary>Stops the flush timers and writes every store with pending changes.</summary>
    public void Dispose()
    {
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        StoreRecord[] stores;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            stores = [.. _stores.Values];
            foreach (var store in stores)
                store.StopTimer();
        }

        foreach (var store in stores)
            FlushLogged(store);
    }

    /// <summary>One named store: in-memory map plus its persistence state. Data mutations happen under
    /// <see cref="Lock"/>, file writes under <see cref="FlushLock"/>, and the timer is driven under the
    /// service gate.</summary>
    private sealed class StoreRecord(string storeName, string path)
    {
        public readonly string StoreName = storeName;
        public readonly string Path = path;
        public readonly string BackupPath = path + ".bak";
        public readonly object Lock = new();
        public readonly object FlushLock = new();
        public readonly Dictionary<string, string> Data = new(StringComparer.Ordinal);

        /// <summary>Serialized content not yet on disk, or null when the file is up to date.</summary>
        public byte[]? PendingBytes;

        /// <summary>Bumped on every mutation so a flush only marks the version it wrote as clean.</summary>
        public long Version;

        public bool ReadOnly;
        public string? LoadError;
        private Timer? _timer;
        private bool _timerArmed;

        public void MarkDirty(byte[] bytes)
        {
            PendingBytes = bytes;
            Version++;
        }

        public void ArmTimer(TimeSpan dueTime, TimerCallback callback)
        {
            if (_timerArmed)
                return;
            _timerArmed = true;
            _timer ??= new Timer(callback, this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _timer.Change(dueTime, Timeout.InfiniteTimeSpan);
        }

        public void TimerFired() => _timerArmed = false;

        public void StopTimer()
        {
            _timer?.Dispose();
            _timer = null;
            _timerArmed = false;
        }
    }
}
