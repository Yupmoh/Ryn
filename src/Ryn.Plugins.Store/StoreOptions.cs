namespace Ryn.Plugins.Store;

/// <summary>
/// Per-application configuration for the store plugin. Resolved from DI as a singleton, so two
/// windows or hosts in one process can run with independent store policies.
/// </summary>
public sealed class StoreOptions
{
    /// <summary>
    /// Directory holding the store files. When <c>null</c> (the default), the service derives a
    /// per-user, per-app directory from <c>IRynPaths.LocalAppData</c> and the application identifier:
    /// <c>&lt;LocalAppData&gt;/Ryn/&lt;ApplicationId&gt;/store</c> (matching the framework's window-state
    /// convention). Set this explicitly to relocate persistence, e.g. in tests or for portable installs.
    /// </summary>
    public string? DataDirectory { get; set; }

    /// <summary>
    /// Upper bound on the serialized size of one store file. <c>store.set</c> rejects a write that
    /// would push the store over this limit, so a runaway page cannot exhaust the disk. Default 4 MiB.
    /// Set to 0 to disable the limit.
    /// </summary>
    public long MaxStoreBytes { get; set; } = 4L * 1024 * 1024;

    /// <summary>
    /// Upper bound on a single stored value's JSON text. Default 1 MiB. Set to 0 to disable the limit.
    /// </summary>
    public long MaxValueBytes { get; set; } = 1024 * 1024;

    /// <summary>
    /// Debounce window before a mutation is flushed to disk. Consecutive writes coalesce into one
    /// atomic file replace. Default 250 ms.
    /// </summary>
    public TimeSpan FlushDebounce { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Name of the implicit store used when a command omits the <c>store</c> argument.</summary>
    public string DefaultStore { get; set; } = "default";
}
