# Store plugin (`Ryn.Plugins.Store`)

Persistent JSON key-value settings for your app, stored per named *store* in the user's
application-data directory. Pure C#, NativeAOT-safe.

```bash
dotnet add package Ryn.Plugins.Store
```

```csharp
services.AddRynStore(store =>
{
    // All optional; defaults shown.
    // store.DataDirectory   -> <LocalAppData>/Ryn/<ApplicationId>/store
    // store.MaxStoreBytes   -> 4 MiB per store file
    // store.MaxValueBytes   -> 1 MiB (UTF-8) per value
    // store.FlushDebounce   -> 250 ms
    // store.DefaultStore    -> "default"
});
```

In `ryn.json`:

```json
{ "capabilities": { "store": true } }
```

## Commands

| Command | Arguments | Notes |
|---------|-----------|-------|
| `store.get` | `key`, `store?` | Returns the value verbatim, or `null` when the key does not exist. |
| `store.set` | `key`, `value` (any JSON), `store?` | Writes immediately to memory, persists debounced. |
| `store.delete` | `key`, `store?` | Returns whether the key existed. |
| `store.has` | `key`, `store?` | Tells a stored `null` from a missing key. |
| `store.keys` | `store?` | Sorted key list. |
| `store.clear` | `store?` | Emits one `store.change` with a null key. |
| `store.flush` | `store?` | Flushes to disk immediately instead of waiting for the debounce window; rejects if the write fails. |

The optional `store` argument selects a named store; omitting it uses the default store. Store
names must be 1–64 characters of `a-z0-9_-` (lowercase, no dots or separators) and not a Windows
device name such as `con` or `nul`, so a name can never path-traverse out of the data directory or
share a file with another name on a case-insensitive disk.

Every named store is readable and writable by any page that holds the `store` capability; the
plugin does not isolate stores from each other or from the page. Keep secrets the page must not see
out of it.

```javascript
await window.__ryn.invoke('store.set', { key: 'theme', value: { mode: 'dark', size: 12 } });
const theme = await window.__ryn.invoke('store.get', { key: 'theme' }); // { mode: 'dark', size: 12 }
await window.__ryn.invoke('store.set', { key: 'recent', value: ['a.txt'], store: 'workspace' });
```

## Change events

Every mutation is emitted to the main window's page, the same delivery as the other plugin events:

```javascript
window.__ryn.on('store.change', change => {
  // change = { store: 'default', key: 'theme'|null, value: <json>|null }
  // key/value are null for clear; value is null for delete.
});
```

Host-side writes made while no page is live (before the webview exists or after it closed) still
succeed; there is simply nobody to notify.

## Persistence guarantees

- One JSON file per store (`<DataDirectory>/<name>.json`), keys sorted for a stable, diffable file.
- Writes are debounced (default 250 ms from the first unsaved change; later writes do not push the
  flush back) and flushed atomically: temp file → `fsync` → `File.Replace` into place, with the
  previous file kept as `<name>.json.bak`. On macOS and Linux the replace is a hard link plus one
  `rename(2)`, so the store file always exists, and the directory is fsynced afterwards so the
  rename itself is durable. If a crash leaves only the backup, the next start loads it.
- Pending writes are flushed when the service is disposed and when the process exits normally
  (`app.Run()` returning from `Main` is enough). Ctrl+C and, on macOS and Linux, SIGTERM (`kill`,
  systemd, logout) shut a Ryn app down that way too. A crash or a killed process (SIGKILL) can lose
  at most the last debounce window.
- Size limits: `store.set` refuses a write that would exceed `MaxValueBytes` per value or
  `MaxStoreBytes` per store file, and values nested more than 63 levels deep.
- **A corrupt file is never silently wiped.** If a store file fails to parse at load, it is moved
  aside to `<name>.json.corrupt-<timestamp>` (preserved verbatim), the error is recorded in
  `StoreService.LoadErrors` and logged, and the data is recovered from the `.bak` when possible.
  When there is no recoverable backup, or the corrupt file cannot be moved aside, the store stays
  read-only and every write throws rather than overwriting it.
- A store file that cannot be *read* (permissions, a lock held by another process) is not treated
  as corrupt: it is left untouched, the error lands in `LoadErrors`, and the store refuses writes
  until the app restarts.
- Thread-safe across concurrent windows: mutations serialize on a per-store lock, and flushes of
  one store take turns, so a write that lands during a flush is written by the next one. One
  process owns a store directory; two app instances writing the same store overwrite each other.

## C# service

`StoreService` (registered in DI) exposes the same operations to host code: `Get`, `Set`, `Delete`,
`Has`, `Keys`, `Clear`, `FlushNow`, and the `Changed` event. Values cross the API as raw JSON text.

```csharp
var store = serviceProvider.GetRequiredService<StoreService>();
store.Set("default", "theme", """{"mode":"dark"}""");
store.Changed += change => Console.WriteLine($"{change.Store}/{change.Key} = {change.ValueJson}");
```

## Where files live

By default under `IRynPaths.LocalAppData` + `Ryn/<ApplicationId>/store` — on macOS
`~/Library/Application Support/Ryn/com.example.myapp/store/`, on Windows
`%LOCALAPPDATA%\Ryn\com.example.myapp\store\`, on Linux
`${XDG_DATA_HOME:-~/.local/share}/Ryn/com.example.myapp/store/`. The id is
`RynOptions.ApplicationId` when the app sets one, and the entry assembly name otherwise (so apps
left on the framework default never share a store). On macOS and Linux the directory is created
(or tightened) to mode `0700` and store files are written `0600`, so other users on the machine
cannot read them. Override with `StoreOptions.DataDirectory` for tests or portable installs. A relative
`DataDirectory` is resolved against the app directory (`AppContext.BaseDirectory`), never the
current working directory.
