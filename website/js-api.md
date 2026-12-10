# `window.__ryn`: JavaScript API

Ryn injects a small bridge object, `window.__ryn`, into every page it hosts (same-origin
`ryn://` content and loopback dev-server URLs). Your frontend uses it to call C#
backend commands and to listen for events pushed from the host.

> [!NOTE]
> This page documents the bridge as it exists in `src/Ryn.Core/RynWebView.cs`
> (`BuildBridgeScript`). The bridge is intentionally tiny; the *command catalog*
> lives in the [plugin command reference](commands/fs.md), and events are
> listed in the relevant guides ([webview panes](../docs/webview-panes.md),
> [notifications](../docs/notifications.md), [multi-window](../docs/multi-window.md)).

## `window.__ryn.invoke(command, args?)` → `Promise`

Calls a C# `[RynCommand]` method and resolves with its result.

- **`command`** (string): the exact command name, e.g. `'app.greet'` or `'fs.readTextFile'`.
- **`args`** (object, optional): a JSON object whose keys match the C# parameter
  names. Omitted for parameterless commands (`{}` and `undefined` are equivalent).
- **Resolves** with the command's return value: primitives, arrays, `null`, and
  source-generated DTOs all round-trip as JSON. Commands that return `undefined`
  resolve with `undefined`.
- **Rejects** with an `Error` when the command is unknown, denied by your
  `ryn.json` capabilities, throws in C#, or when no host response arrives within
  `RynOptions.IpcCommandTimeout` (30 seconds by default): the error message carries
  the command name.

```javascript
const greeting = await window.__ryn.invoke('app.greet', { name: 'World' });
const sum = await window.__ryn.invoke('app.add', { a: 2, b: 3 });
const files = await window.__ryn.invoke('fs.readDir', { path: '.' });
```

The call is an `XMLHttpRequest` POST to the `ryn://` scheme handler (or the loopback
IPC server in dev-server mode), authenticated with a per-load token that Ryn injects
alongside the bridge (your code never handles it). Requests only ever go to the page's
own origin, so a page loaded from a remote URL (via `opts.Url`) has no working IPC.

## `window.__ryn.on(event, callback)`

Subscribes `callback(data)` to an event emitted from C#. Events arrive only while the
page is loaded; there is no replay of events emitted before subscription.

```javascript
window.__ryn.on('dataUpdated', (data) => console.log('updated:', data.count));
```

Emit from C# with `webView.EmitEvent(name, payload)`; see the
[getting-started guide](../docs/getting-started.md) for the C# side. Framework- and
plugin-emitted events are listed in the guides: `fileDrop` (webview), `window.focused`
/ `window.blurred` / `window.resized` / `window.stateChanged` (window chrome),
`shell.pty.stdout.<sessionId>` / `shell.pty.exit.<sessionId>` (PTY output),
notification activation events, and the per-pane events in the
[webview panes guide](../docs/webview-panes.md).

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

- The bridge is injected before your content navigates, so `window.__ryn` is
  available from inline scripts on load.
- `window.__ryn.invoke` works in the top frame; cross-origin iframes (for example a
  third-party captcha widget) never see it and cannot reach IPC.
- In Vite/dev-server mode the bridge is re-injected with an absolute IPC base so the
  same `window.__ryn.invoke` calls keep working against the Ryn backend; see the
  [Vite integration guide](../docs/vite-integration.md).
