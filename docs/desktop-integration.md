# Desktop integration: single instance and launch at login

Two opt-in features: single-instance coordination (one running instance per app per user) and
launch at login (the `Ryn.Plugins.Autostart` plugin).

## Single instance

Enable it on the builder:

```csharp
var app = RynApplication.CreateBuilder()
    .UseSingleInstance("com.example.myapp")
    .Build();
```

The id names the election, so every launch of the same app must use the same id and different
apps must use different ids. Without an argument, `UseSingleInstance()` uses
`RynOptions.ApplicationId` when the app sets one. When it does not, the id is the entry assembly
name instead: the unset `ApplicationId` default (`com.ryn.app`) is shared by every Ryn app, and
two unrelated apps keyed by it would elect each other, so the second app would hand its launch
to the first and never open. The chosen id is logged at startup (`Single-instance id '…'`). The
`Ryn:SingleInstanceId` configuration key sets the id too.

### What a later launch does

A later launch of the same app by the same user:

1. Hands its command-line arguments (without argv[0]) and working directory to the running
   instance.
2. Exits with code 0 **before any window, plugin initialization or native event loop exists**.

The running instance then:

1. Raises `RynApplication.SecondInstanceLaunched` on a background thread with
   `SecondInstanceEventArgs { Args, WorkingDirectory }`.
2. Raises `DeepLinkReceived` too when the arguments contain a URL for one of the app's
   `DeepLinkSchemes`. On Windows and Linux the OS starts a new process for every deep link, and
   with single instance on, that process hands its URL over this way.
3. Brings its main window to the user (`IRynWindow.Activate()`: shown if hidden, restored if
   minimized, focused, and on macOS the app is activated). A handler can opt out:

   ```csharp
   app.SecondInstanceLaunched += (_, e) =>
   {
       OpenDocuments(e.Args, e.WorkingDirectory);
       e.ActivateMainWindow = false; // stay in the background
   };
   ```
4. Emits the `app.secondInstance` JavaScript event on the main window:

   ```javascript
   window.__ryn.on('app.secondInstance', (launch) => {
       // launch = { args: ["--flag"], workingDirectory: "/some/dir" }
   });
   ```

A launch that arrives while the instance is still starting is applied as soon as the main window
exists; a page that registers its listener later can ask the app for state through a command
instead (see `samples/SingleInstanceApp`).

The JavaScript event is capability-gated like a command of the same name:
`"app": { "allow": ["greet"] }` does not deliver it, while `"app": true` or
`"app": { "allow": ["secondInstance"] }` does. The C# event is always raised.

### How the election works

- **macOS and Linux.** The election is an exclusive `flock(2)` on a lock file. The kernel
  releases it when the holder exits for any reason, so `kill -9` cannot wedge the next launch.
  The files live in a private directory: `$XDG_RUNTIME_DIR/ryn-si-<uid>` on Linux and
  `$TMPDIR/ryn-si-<uid>` on macOS, with the temp directory as the Linux fallback. The directory is
  0700; a symlink, or a directory this user cannot chmod (one another user planted in a shared
  `/tmp`), is refused. File names are a SHA-256 hash of the id, so an id cannot inject a path.
  The instance holding the lock serves a Unix-domain socket (mode 0600) and checks every
  connection's peer user id (macOS `getpeereid`, Linux `SO_PEERCRED`) before reading it. Only the
  lock holder ever removes or binds the socket path, so a socket left behind by a crash is
  replaced safely and a live instance's socket is never removed.
- **Windows** (compile-checked only, not yet run on Windows). A named `Local\` mutex elects the
  instance, which serves a named pipe; both ends use `PipeOptions.CurrentUserOnly`, so the pipe
  admits only the current user and the client refuses a pipe another user created.
- **Handover.** The later launch sends a length-prefixed JSON payload of at most 1 MiB and waits
  for a one-byte answer. Every step has a deadline: the running instance gives each connection
  2 seconds, and a launch that gets no answer retries the election for up to 5 seconds in
  total, so a running instance that crashed or is shutting down is replaced instead of losing
  the launch.
- **Degrading.** When coordination is impossible (no usable directory, lock or socket, or a
  running instance that never answers within 5 seconds), the launch logs a warning and continues
  as an ordinary additional instance instead of failing.

On macOS, Finder and `open` already reuse the running copy of an `.app` bundle through
LaunchServices. `UseSingleInstance` covers the other paths: running the executable directly or
from a terminal, `open -n`, and launchd.

## Launch at login (autostart)

Register the plugin:

```csharp
services.AddRynAutostart(opts =>
{
    // Optional. Defaults to RynOptions.ApplicationId when the app sets one, otherwise to the entry
    // assembly name. Letters, digits, '.', '-' and '_' only.
    opts.EntryName = "com.example.myapp";
    // Arguments the app is launched with at login.
    opts.Args.Add("--start-minimized");
});
```

From C# (resolve `AutostartService` from DI):

```csharp
var autostart = app.Services.GetRequiredService<AutostartService>();
autostart.Enable();                   // create or replace the entry with the configured arguments
autostart.Enable(["--tray"]);         // or with explicit arguments
autostart.IsEnabled();                // true while the entry exists
autostart.Disable();                  // remove the entry (a no-op when it is absent)
```

From JavaScript, after granting the `autostart` capability in `ryn.json`:

```javascript
await window.__ryn.invoke('autostart.enable', {});
await window.__ryn.invoke('autostart.isEnabled', {});   // true or false
await window.__ryn.invoke('autostart.disable', {});
```

`autostart.enable` always uses the arguments configured in C#. The page cannot choose them,
because they would be stored and passed to the app at every login.

Enabling writes a file or registry value that the OS reads **at the next login**. It never starts
the app now, and nothing is loaded into `launchctl`. Enabling again replaces the entry.

| Platform | Mechanism | Location |
|----------|-----------|----------|
| macOS | LaunchAgent plist with `RunAtLoad` | `~/Library/LaunchAgents/<entry>.plist` |
| Linux | XDG autostart desktop entry | `$XDG_CONFIG_HOME/autostart/<entry>.desktop` (`~/.config/autostart` by default) |
| Windows | Value under the HKCU Run key | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`, value `<entry>` |

The entry launches `Environment.ProcessPath`, which inside a macOS bundle is
`Foo.app/Contents/MacOS/Foo`. Enabling fails with `InvalidOperationException` when that path would
not work at the next login: when the app runs under the `dotnet` host (`dotnet App.dll`), or from a
macOS App Translocation mount (a quarantined download run in place; move the app to
`/Applications` first). Arguments are stored as separate `ProgramArguments` strings on macOS,
quoted and escaped per the Desktop Entry Specification on Linux (including `%%` for a literal
`%`), and quoted per the `CommandLineToArgvW` rules on Windows.

The LaunchAgent works for unsigned apps; macOS 13 and later list it under Login Items and may
notify the user that a login item was added. Files are written atomically with mode 0644
(launchd ignores agents that other users can write).
