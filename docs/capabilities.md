# Capabilities (`ryn.json`) Reference

`ryn.json` is the per-app allow-list for IPC commands. It sits next to the executable
(it is copied to the output directory at build time) and is loaded once at startup.
This document is the canonical schema reference; [SECURITY.md](../SECURITY.md) explains
the threat model and the reasoning behind the defaults.

## Top-level shape

```json
{
  "capabilities": {
    "app": true,
    "fs": { "allow": ["readTextFile", "readDir"], "scope": ["$APP_DATA/**"] },
    "shell": {
      "allow": ["execute"],
      "scopedCommands": [ { "name": "git", "args": ["status"] } ],
      "open": { "schemes": ["https", "mailto"] }
    },
    "clipboard": true,
    "notification": true
  },
  "bundle": {
    "identifier": "com.example.myapp",
    "version": "1.0.0",
    "icon": "assets/icon.png"
  }
}
```

The file has independent top-level objects:

- **`capabilities`** — the IPC allow-list, read at runtime by `RynCapabilitiesLoader`.
- **`bundle`** — packaging metadata, read by `ryn bundle` only. It does not affect runtime security.
- **`dev`** (optional): the frontend dev server `ryn dev` starts (`command`) and opens (`url`, an
  `http` loopback URL), read by `ryn dev` only. See the [Dev Loop guide](dev-loop.md).

## JSON schema (editor autocomplete)

The manifest is documented by a JSON Schema published on the documentation site at
<https://yupmoh.github.io/Ryn/schema/ryn.schema.json>. Apps scaffolded by `ryn new`
ship with a `"$schema"` key pointing at it, so editors (VS Code among others) offer
completion and inline validation for `ryn.json` automatically:

```json
{
  "$schema": "https://yupmoh.github.io/Ryn/schema/ryn.schema.json",
  "capabilities": { "app": true }
}
```

The `$schema` key is editor metadata only: `RynCapabilitiesLoader` and `ryn bundle` ignore
it, and nothing fetches the URL at build or run time, so an offline machine or an
unreachable documentation site only costs you editor completion.

The schema is stricter than Ryn. Ryn does not validate `ryn.json` against it at runtime:
unknown or misspelled keys (a top-level `"capability"`, an `"alow"` inside a plugin object)
and keys whose value has the wrong JSON type (`"allow": "readTextFile"` instead of an array)
are silently ignored, so a typo quietly changes what is granted. With `"capability"`, for
example, the file has no `capabilities` object and a release build denies every command.
Only malformed JSON, a plugin value that is not `true`, `false` or an object, a number, boolean,
object or array inside one of the string arrays, or a `scopedCommands` argument that is neither a string
nor `{ "validator": "..." }` stops the app at startup. Keep the `$schema` key so your editor
flags the silent cases.

## The `capabilities` object

Keys are **plugin prefixes** (the part before the dot in a command name). `app` is the
prefix for your own `[RynCommand("app.*")]` methods; each plugin owns its own prefix
(`fs`, `shell`, `terminal`, `clipboard`, `dialog`, `notification`, `audio`, `tray`, `menubar`, `badge`, `globalShortcut`, `webviewPane`, `updater`, `store`, `http`, `autostart`).

Each value is one of three forms:

| Value | Meaning |
|-------|---------|
| `true` | Allow every command in this plugin. |
| `false` | Deny every command in this plugin. |
| `{ ... }` | Fine-grained object form (below). |

### Object form

```json
"fs": {
  "allow": ["readTextFile", "writeTextFile"],
  "deny": ["remove"],
  "scope": ["$APP_DATA/data", "$APP_DATA/**"]
}
```

| Key | Type | Meaning |
|-----|------|---------|
| `allow` | string array | Command names (without the plugin prefix) that are permitted. |
| `deny` | string array | Command names that are blocked. **`deny` always wins** over `allow`. |
| `scope` | string array | Filesystem path scope for `fs.*` (see below). |
| `scopedCommands` | array | Argv templates for the programs the shell plugin may launch (see below). |
| `commands` | string array | Legacy binary-name list for shell. Prefer `scopedCommands`. |
| `open` | object | `shell.open` URL-scheme allow-list (see below). |
| `urlScope` | string array | URL glob scopes for `http.fetch` (see below). An empty array is an explicit deny-all. |

Notes:

- If you supply only `deny` (no `allow`), every other command in that plugin is allowed
  and the listed ones are blocked. Supply `allow` to switch to a strict allow-list.
- An object with neither `allow` nor `deny` grants no commands; it only carries scopes.
- Command-name matching is case-insensitive.
- Two internal framework commands, `__ryn.console` and `__ryn.fileDrop`, bypass capabilities
  by design; any other `__ryn.*` name is denied.

## Filesystem `scope`

`scope` restricts which paths `fs.*` commands may touch.

Scope entries are resolved **once, when `ryn.json` is loaded, against the app directory**
(`AppContext.BaseDirectory`, the directory holding the executable). They are never resolved
against the current working directory, which depends on how the app was launched.

- **Absolute paths** are used as-is.
- **Relative paths** are resolved against the app directory. In a plain entry `..` segments are
  collapsed, so `"$APP_DATA/../Resources"` reaches a macOS bundle's `Contents/Resources`. A glob
  entry is kept verbatim, so one containing `..` matches nothing.
- **Variable:** `$APP_DATA` expands to the app directory. It is the only supported variable:
  `~` and `$HOME` are not expanded in scope entries, so `"~/docs"` names a `~` folder inside
  the app directory. Use an absolute path to grant anything outside it.
- **Globs:** `*` matches within a directory, `**` matches across directories, `?` matches
  a single character. Example: `"$APP_DATA/**"` allows everything under the app directory.
- An **empty** `"scope": []` is an explicit deny-all: no path is in scope. An empty string
  entry (`""`) is rejected when `ryn.json` is loaded.

Request paths sent by the page are **normalized before matching**: a leading `~` or `$HOME`
expands to the user's home directory, a relative path is resolved against the app directory,
`..` segments are collapsed, and symlinks are resolved at every component. Only the resulting
canonical path is checked against the scope, so `..`, a symlink, a percent-encoded separator
(which is never decoded) or, on macOS and Linux, a backslash (an ordinary filename character
there) cannot reach outside it.

```json
"fs": { "allow": ["readTextFile"], "scope": ["$APP_DATA/content/**"] }
```

## Http `urlScope`

`urlScope` restricts which URLs `http.fetch` may contact. Entries are full-URL globs matched
against the normalized request URL (scheme, host, optional `:port`, path). The query string is not
part of the match:

```json
"http": { "allow": ["fetch"], "urlScope": ["https://api.example.com/**", "https://*.example.com:8443/*"] }
```

- `*` matches within one segment (no `/`), `**` across segments; matching is case-insensitive.
- Default ports are stripped, so a `https://host/**` scope covers `https://host:443/...` too.
- The path is matched after resolving dot segments and decoding `%2F`/`%5C`, so an encoded
  `../` cannot step outside a path-prefix scope.
- **Deny-by-default:** with no scopes configured (here or via `HttpOptions.AllowedScopes`), every
  fetch is rejected. Like `fs.scope`, declared urlScopes are the maximum allowed set: they are used
  directly when the app sets no programmatic scopes, and otherwise act as a ceiling the programmatic
  scopes must also satisfy. An empty `"urlScope": []` is an explicit deny-all that overrides the
  programmatic scopes.
- Every redirect hop is re-checked against the scopes, and private/loopback/link-local destinations
  (checked on the resolved IP) are blocked unless the app sets `AllowPrivateNetworks`.
  See [docs/http.md](http.md) for the full policy reference.

## Shell `scopedCommands`

The shell plugin is the highest-risk surface. Prefer **`scopedCommands`** (argv templates)
over the legacy binary-only `commands` list.

```json
"shell": {
  "allow": ["execute"],
  "scopedCommands": [
    { "name": "git", "args": ["status"] },
    { "name": "git", "args": [ { "validator": "^(log|show)$" }, { "validator": "^[\\w./-]+$" } ] }
  ]
}
```

- `name` is the command binary, resolved once at startup on the absolute `PATH` entries
  (relative entries such as `.` are skipped). A name containing a path separator is a path:
  absolute ones are used as-is and relative ones are resolved against the app directory,
  never the working directory.
- `args` is an ordered list of argument rules. Each entry is either a **string literal**
  (matched exactly) or an object `{ "validator": "<regex>" }` matched as a full-string regex.
- The invocation's argv must match a scope **exactly**, including length. `"args": []` allows
  the program with no arguments; omitting `args` allows **any** arguments (avoid it).
- **Never allowlist an interpreter** (`bash`, `sh`, `cmd.exe`, `powershell`) or a flexible
  tool (`env`, `xargs`, `find`, `cat`) — that turns `shell.execute` into arbitrary code
  execution and defeats the sandbox.

## The `app` prefix and framework events

`app.*` commands are yours to define. The framework also emits one JavaScript event under
this prefix: `app.secondInstance`, the single-instance notification (see
[desktop-integration.md](desktop-integration.md)). Its name is capability-checked exactly
like a command, so an app granting `"app": { "allow": ["greet"] }` does not deliver the
event while `"app": true` does.

## Terminal sessions

The acknowledged terminal transport is opt-in at both registration and capability layers. Register
`AddRynShell(...)` with a narrow command policy, then `AddRynTerminal()`, and grant only the terminal commands
the frontend needs:

```json
"terminal": {
  "allow": ["create", "attach", "read", "ack", "write", "detach", "terminate", "checkpoint", "claimResize", "resize", "releaseResize", "status"]
},
"shell": {
  "scopedCommands": [ { "name": "my-terminal-program", "args": [] } ]
}
```

The `terminal` grant authorizes access to the session protocol; it does not bypass the `ShellOptions` and
`shell.scopedCommands` executable/argument policy applied at process creation. Session, attachment, and resize
lease handles are opaque capabilities bound to the host-observed originating window. Never persist or expose
the create result's access token to unrelated pages. Default retention is memory-only; in-process sessions do
not survive host process exit.

## Shell `open`

`shell.open` only launches URLs whose scheme is allow-listed (default `http`, `https`, `mailto`).

```json
"shell": { "allow": ["open"], "open": { "schemes": ["https", "mailto"] } }
```

Bare paths and `file://` URLs are always rejected.

## Defaults when `ryn.json` is missing

The behavior of a **missing** `ryn.json` (or a present file with no `capabilities` object)
depends on the build configuration:

- **Debug** build: falls back to **allow-all** for local convenience.
- **Release** build: **fails closed and denies everything**, and logs a one-time startup
  warning so the misconfiguration is obvious rather than silently inert.

Always ship a `ryn.json` with your app. An empty `"scope": []` or `"commands": []` is an
explicit deny-all.

## The `bundle` object

`bundle` is read by `ryn bundle` to populate packaging metadata. It has no effect at runtime.

| Key | Type | Used by | Meaning |
|-----|------|---------|---------|
| `identifier` | string | macOS, Windows | Reverse-DNS app id (e.g. `com.example.myapp`). Default `com.ryn.<project name>`. |
| `version` | string | all | Bundle version. Default `1.0.0`; `--version` takes precedence. |
| `icon` | string | all | Path to a PNG/`.icns`/`.ico`; `--icon` takes precedence. |
| `sign` | string | macOS | Signing identity; `--sign` takes precedence. |
| `manufacturer` | string | Windows | Vendor name written into the installer metadata. Default: the project name. |
| `categories` | string | Linux | Desktop-entry `Categories` (default `Utility;`). |
| `comment` | string | Linux | Desktop-entry `Comment` (the launcher tooltip). |
| `deepLinkSchemes` | string array | macOS | URL schemes registered in the app bundle's `Info.plist`; ignored when `--deep-link-scheme` is passed. Windows and Linux register schemes at runtime from `RynOptions.DeepLinkSchemes`. |

```json
"bundle": {
  "identifier": "com.example.myapp",
  "version": "1.0.0",
  "icon": "assets/icon.png",
  "deepLinkSchemes": ["myapp"]
}
```

See [Getting Started](getting-started.md) and [SECURITY.md](../SECURITY.md) for fuller
walkthroughs of configuring and shipping a secure app.
