# The Dev Loop

`ryn dev` builds your project, launches the app, and watches for changes:

- **Frontend changes** (`wwwroot/`) are synced to the output directory and the main window's
  page is **reloaded in place**: no restart, so the window and the app process (with all of
  its C# state) survive. The page itself reloads, so in-page JavaScript state starts fresh.
  The CLI logs `Reloaded the page in place.` for each reload.
- **C# changes** (`.cs`) still trigger a full rebuild and app restart.

Both watchers wait for 300 ms of quiet before acting, so a burst of saves (or a formatter
rewriting several files) produces one reload or one rebuild, and the last change in the
burst is never dropped.

## The dev-only reload channel

For the in-place reload to work, the running app has to accept a "reload now" instruction
from the CLI. That channel is strictly a development tool, and it is built so shipped apps
gain **no attack surface**:

1. `ryn dev` generates a fresh random token and reserves a free loopback port, then sets two
   environment variables in the child process it launches:
   `RYN_DEV_RELOAD_PORT` and `RYN_DEV_RELOAD_TOKEN`.
2. The app starts a tiny TCP listener on `127.0.0.1` **only when both variables are present
   and the app is a debug build** (detected the same way the capability loader detects a
   development host, via the entry assembly's `DebuggableAttribute`).
3. On a frontend change, the CLI connects to that port, presents the token, and the app
   reloads its current page, which re-runs the `ryn://` scheme handler, the local HTTP
   server, or the dev-server URL, so the freshly-written content is picked up.

Consequences:

- A **Release build ignores the variables entirely**, even if someone sets them by hand: no
  listener starts and nothing can be reloaded remotely. Shipped apps are unaffected.
- A debug app launched by anything other than `ryn dev` has no handshake variables, so it
  never opens the listener either.
- The app removes the handshake variables from its own environment at startup, in every
  build, so processes it spawns (Shell plugin commands, terminals, sidecars) never inherit
  the token.
- The listener binds loopback only and checks the per-run token on every request, so a local
  process that merely guessed the port cannot trigger reloads. A request can do nothing but
  reload the page, and slow, silent or flooding connections are dropped without delaying the
  CLI's request.
- If the channel is unavailable (for example the app was started by hand, or the reserved
  port was lost to a bind race), `ryn dev` falls back to the old behavior and restarts the
  app on the next frontend change, so dev keeps working either way.

## Auto-starting a frontend dev server (`dev.command` / `dev.url`)

If your UI is served by a frontend dev server (Vite, a plain static server, …), add a `dev`
section to `ryn.json` and `ryn dev` will run it for you, no second terminal:

```json
{
  "dev": {
    "command": "npm run dev",
    "url": "http://localhost:5173"
  }
}
```

- `dev.command` runs in the project directory through the platform shell (`/bin/sh -c` on
  Unix, `cmd /d /s /c` on Windows), exactly as written, so compound commands like
  `npm run dev` work as-is.
- `dev.url` is where the webview opens. It must be an `http` URL on `localhost`,
  `127.0.0.1` or `[::1]`: the app trusts that origin for IPC, so it never accepts a remote
  one. `ryn dev` waits (up to 30 seconds) for that URL to start accepting connections before
  launching the app, and passes the URL to the child process via the `RYN_DEV_URL`
  environment variable. A debug build honors it with no code change in your `Program.cs`;
  a Release build ignores it.
- If something is already listening on `dev.url` (say you started Vite yourself), `ryn dev`
  reuses it instead of starting a second server.
- Both keys are required; a section with only one of them, or a non-loopback `dev.url`, is
  ignored with a warning.
- A `dev` section takes precedence over Vite auto-detection; passing `--vite` explicitly
  ignores it.
- When `ryn dev` exits, the dev server it started (and its whole process tree) is stopped.

Once the webview is pointed at a dev server, that server's own tooling takes over:
Vite-style setups do their own hot module replacement, so page reloads are rarely needed
and `ryn dev` does not send any for Vite mode (see the
[Vite Integration Guide](vite-integration.md)). For a dev server that serves static files
from `wwwroot/`, `ryn dev` still watches `wwwroot/` and reloads the page in place on change.

## Framework targeting

Output paths are resolved through MSBuild (`--getProperty`), so apps targeting `net11.0` or
newer work out of the box: `ryn dev` launches from the real `bin/Debug/<tfm>` directory and
`ryn build` reports the real publish output. A multi-targeted project (`TargetFrameworks`)
is built and run for the first framework it lists.

## Stopping

`Ctrl+C` (or closing the terminal) tears down the app and the dev server on every exit path,
including `SIGTERM`/`SIGHUP`, and also while the first build or the dev server's startup is
still in progress.

Whenever `ryn dev` stops the app (on exit and before a C# restart), it first asks it to close
the way a user would (`SIGINT` on macOS and Linux, a window close on Windows), so the app's exit
handlers run: the store plugin, for example, flushes its last debounced writes. An app that has
not exited after 3 seconds is killed, and so is anything it started and left running.
