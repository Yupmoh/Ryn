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
    // store.MaxValueBytes   -> 1 MiB per value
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
| `store.get` | `key`, `store?` | Returns the value verbatim. Throws `KeyNotFound` when missing — check `store.has` first. |
| `store.set` | `key`, `value` (any JSON), `store?` | Writes immediately to memory, persists debounced. |
| `store.delete` | `key`, `store?` | Returns whether the key existed. |
| `store.has` | `key`, `store?` | |
| `store.keys` | `store?` | Sorted key list. |
| `store.clear` | `store?` | Emits one `store.change` with a null key. |
| `store.flush` | `store?` | Flushes to disk immediately instead of waiting for the debounce window. |

The optional `store` argument selects a named store; omitting it uses the default store. Store
names must be 1–64 characters of `A-Za-z0-9_-` — no dots or separators — so a store name can never
path-traverse out of the data directory.

```javascript
await window.__ryn.invoke('store.set', { key: 'theme', value: { mode: 'dark', size: 12 } });
const theme = await window.__ryn.invoke('store.get', { key: 'theme' }); // { mode: 'dark', size: 12 }
await window.__ryn.invoke('store.set', { key: 'recent', value: ['a.txt'], store: 'workspace' });
```

## Change events

Every mutation is broadcast to every page:

```javascript
window.__ryn.on('store.change', change => {
  // change = { store: 'default', key: 'theme'|null, value: <json>|null }
  // key/value are null for clear.
});
```

## Persistence guarantees

- One JSON file per store (`<DataDirectory>/<name>.json`), keys sorted for a stable, diffable file.
- Writes are debounced (default 250 ms) and flushed atomically: temp file → `fsync` → rename into
  place, with the previous file kept as `<name>.json.bak`. A crash between the two renames is
  recovered from the backup at the next start instead of losing the store.
- Size limits: `store.set` refuses a write that would exceed `MaxValueBytes` per value or
  `MaxStoreBytes` per store file.
- **A corrupt file is never silently wiped.** If a store file fails to parse at load, it is moved
  aside to `<name>.json.corrupt-<timestamp>` (preserved verbatim), the error is recorded in
  `StoreService.LoadErrors` and logged, and the data is recovered from the `.bak` when possible.
  When there is no recoverable backup, the store stays read-only and every write throws rather
  than overwriting the preserved copy.
- Thread-safe across concurrent windows: all mutations serialize on a per-store lock.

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
`${XDG_DATA_HOME:-~/.local/share}/Ryn/com.example.myapp/store/`. The app id comes from
`RynOptions.ApplicationId` (falls back to the entry assembly name). Override with
`StoreOptions.DataDirectory` for tests or portable installs.
