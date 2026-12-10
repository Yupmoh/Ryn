# `window.__ryn`: JavaScript API

Ryn injects a small bridge object, `window.__ryn`, into the pages it hosts: content served
from `ryn://app` or Ryn's local HTTP server, a loopback dev-server URL (for example Vite),
and any origin you add to `RynOptions.AllowedOrigins`. Your frontend uses it to call C#
backend commands and to listen for events pushed from the host.

> [!NOTE]
> This page documents the bridge as it exists in `src/Ryn.Core/RynWebView.cs`
> (`BuildBridgeScript`). The bridge is intentionally tiny; the *command catalog*
> lives in the [plugin command reference](commands/index.md), and events are
> listed in the relevant guides ([webview panes](../docs/webview-panes.md),
> [notifications](../docs/notifications.md), [multi-window](../docs/multi-window.md)).

## `window.__ryn.invoke(command, args?)` → `Promise`

Calls a C# `[RynCommand]` method and resolves with its result.

- **`command`** (string): the exact command name, e.g. `'app.greet'` or `'fs.readTextFile'`.
- **`args`** (object, optional): a JSON object whose keys match the C# parameter
  names. Omitted for parameterless commands (`{}` and `undefined` are equivalent).
- **Resolves** with the command's return value: primitives, arrays, `null`, and
  source-generated DTOs all round-trip as JSON. Commands that return `void`, `Task`, or
  `ValueTask` resolve with `null`.
- **Rejects** with an `Error` when the command is unknown, denied by your `ryn.json`
  capabilities, or throws in C#. With the Ryn NuGet packages (release builds) the message
  is the generic `Command failed`, so page script never sees host paths or exception
  details; the real reason is logged on the host. Only a Debug build of Ryn itself sends the
  exception message to the page.
- **Rejects** with `IPC timeout: <command>` when no host response arrives within
  `RynOptions.IpcCommandTimeout` (30 seconds by default), and with
  `IPC network error: <command>` when the request cannot be delivered.

```javascript
const greeting = await window.__ryn.invoke('app.greet', { name: 'World' });
const sum = await window.__ryn.invoke('app.add', { a: 2, b: 3 });
const files = await window.__ryn.invoke('fs.readDir', { path: '.' });
```

The call is an `XMLHttpRequest` POST to the page's own origin (the `ryn://` scheme handler
or Ryn's local server) or, in dev-server mode, to Ryn's loopback IPC server. Each request
carries a random token, unique to each webview, that Ryn injects alongside the bridge; your
code never handles it. A page loaded from a remote URL (via `opts.Url`) still gets
`window.__ryn`, but its relative IPC requests go to the remote server, so IPC does not work
there; Ryn writes a warning to the page console when it loads such a page. A window a page
opens with `window.open` over a URL whose origin the app does not already trust gets no
`window.__ryn` at all (see [multi-window](../docs/multi-window.md)).

## `window.__ryn.on(event, callback)`

Subscribes `callback(data)` to an event emitted from C#. Events arrive only while the
page is loaded; there is no replay of events emitted before subscription.

```javascript
window.__ryn.on('dataUpdated', (data) => console.log('updated:', data.count));
```

Emit from C# with `webView.EmitEvent(name, payload, typeInfo)` (or the raw-JSON
`EmitEvent(name, json)` overload); see the
[getting-started guide](../docs/getting-started.md) for the C# side. Events the framework
and plugins emit include:

- `fileDrop` with `{ files, x, y }` when files are dropped on the page;
- `window.focused`, `window.blurred`, `window.moved`, `window.resized`,
  `window.stateChanged`, and `window.closeCancelled` from the window chrome;
- `shell.stdout.<pid>`, `shell.stderr.<pid>`, and `shell.exit.<pid>` for processes started
  with `shell.spawn`, and `shell.pty.stdout.<sessionId>` / `shell.pty.exit.<sessionId>` for
  `shell.pty` sessions;
- `store.change` with `{ store, key, value }` on the main window's page after every store
  write, delete or clear (see the [store guide](../docs/store.md));
- `app.secondInstance` with `{ args, workingDirectory }` on the main window when a second launch
  of a single-instance app is forwarded; it is delivered only when `ryn.json` would allow an
  `app.secondInstance` command (see the [desktop integration guide](../docs/desktop-integration.md));
- notification activation events (see the [notifications guide](../docs/notifications.md))
  and the per-pane events in the [webview panes guide](../docs/webview-panes.md).

## `window.__ryn.off(event, callback)`

Removes a previously registered listener. Passing a callback that was never
registered for `event` is a no-op.

```javascript
const handler = (data) => { /* ... */ };
window.__ryn.on('dataUpdated', handler);
window.__ryn.off('dataUpdated', handler);
```

## Internal members

Everything else on `window.__ryn` (`_emit`, `eval`, `_ipcBase`) is framework
infrastructure: C# executes scripts and pushes events through it. Do not call it
from application code; it changes between versions without notice.

## Platform notes

- The bridge is injected when the document is created, before your scripts run, so
  `window.__ryn` is available from inline scripts on load.
- It is injected into the top frame only. Iframes, including cross-origin widgets such as
  a captcha, never get their own copy and cannot reach IPC.
- In Vite/dev-server mode the bridge is injected with an absolute IPC base so the
  same `window.__ryn.invoke` calls keep working against the Ryn backend; see the
  [Vite integration guide](../docs/vite-integration.md).
