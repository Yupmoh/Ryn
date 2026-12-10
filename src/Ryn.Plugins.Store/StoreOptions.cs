namespace Ryn.Plugins.Store;

/// <summary>
/// Per-application configuration for the store plugin. Resolved from DI as a singleton, so two
/// windows or hosts in one process can run with independent store policies.
/// </summary>
public sealed class StoreOptions
{
    /// <summary>
    /// Directory holding the store files. When <c>null</c> (the default), the service uses
    /// <c>&lt;LocalAppData&gt;/Ryn/&lt;ApplicationId&gt;/store</c> from <c>IRynPaths.LocalAppData</c>, with
    /// <c>RynOptions.ApplicationId</c> when the app sets one and the entry assembly name otherwise.
    /// Set this explicitly to relocate persistence, e.g. in tests or for portable installs. A relative path is
    /// resolved against the app directory (<see cref="AppContext.BaseDirectory"/>), not the current directory.
    /// On macOS and Linux the directory is created (or tightened) to mode 0700 and store files are written 0600.
    /// </summary>
    public string? DataDirectory { get; set; }

    /// <summary>
    /// Upper bound on the serialized size of one store file, in bytes. <c>store.set</c> rejects a write
    /// that would push the store over this limit, so a runaway page cannot exhaust the disk. Default
    /// 4 MiB. Set to 0 to disable the limit.
    /// </summary>
    public long MaxStoreBytes { get; set; } = 4L * 1024 * 1024;

    /// <summary>
    /// Upper bound on a single stored value's JSON text, in UTF-8 bytes. Default 1 MiB. Set to 0 to
    /// disable the limit.
    /// </summary>
    public long MaxValueBytes { get; set; } = 1024 * 1024;

    /// <summary>
    /// Delay between the first unsaved mutation and its flush to disk. Writes made in the meantime
    /// coalesce into the same atomic file replace; later writes do not push the flush back, so a
    /// steady stream of mutations still reaches disk every window. Default 250 ms.
    /// </summary>
    public TimeSpan FlushDebounce { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Name of the implicit store used when a command omits the <c>store</c> argument.</summary>
    public string DefaultStore { get; set; } = "default";
}
