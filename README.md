![Ryn: Rich Yet Native](https://raw.githubusercontent.com/Yupmoh/Ryn/main/assets/logo.png)

[![Build & Test](https://github.com/Yupmoh/Ryn/actions/workflows/build.yml/badge.svg)](https://github.com/Yupmoh/Ryn/actions/workflows/build.yml)
[![Docs](https://github.com/Yupmoh/Ryn/actions/workflows/docs.yml/badge.svg)](https://yupmoh.github.io/Ryn/)
[![NativeAOT](https://github.com/Yupmoh/Ryn/actions/workflows/aot.yml/badge.svg)](https://github.com/Yupmoh/Ryn/actions/workflows/aot.yml)
[![NuGet](https://img.shields.io/nuget/vpre/Ryn.svg)](https://www.nuget.org/packages/Ryn)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](https://github.com/Yupmoh/Ryn/blob/main/LICENSE)

**Rich Yet Native.** A lightweight, cross-platform .NET framework for building desktop apps with web UIs.

Created & maintained by [Moh](https://github.com/Yupmoh)

Ryn gives .NET developers the Tauri experience without leaving C#. You write the UI in HTML, CSS, and JavaScript, the backend in C#, and ship a small NativeAOT binary that runs on the operating system's own webview.

## Why Ryn?

- **C# backend, web frontend:** write the UI in HTML/CSS/JS and the backend in C#, wired together by `[RynCommand]` source-generated IPC.
- **Lightweight:** uses the native OS webview (WebView2, WKWebView, WebKitGTK) instead of bundling Chromium.
- **NativeAOT:** small, self-contained binaries (~5 MB) with no runtime dependency.
- **Cross-platform:** Windows, macOS, and Linux.
- **Plugin system:** FileSystem, Dialog (native pickers), Clipboard, Shell (spawn/PTY streaming), Notification (with activation events), Audio, Tray, MenuBar (native menus + roles), Badge (dock/taskbar), GlobalShortcut (system-wide hotkeys), WebViewPane (embedded browser panes), and a signed Auto-updater.
- **Embedded browser panes:** N real webviews per window (no bundled Chromium) with per-pane sessions, user agents, background colors, find-in-page, screenshots, downloads, permission prompts, crash recovery, suspension, and a CDP passthrough on Windows.
- **Native chrome control:** overlay/hidden title bars driven by declarative `data-webview-*` attributes, traffic-light positioning, window page zoom with coordinate-safe panes/drag regions, and backdrop materials (blur / acrylic / mica).
- **Security model:** `ryn.json` capability scopes, deny-by-default.
- **Branded by default:** every window and bundled `.app`/installer ships with the Ryn icon, overridable per app.

## Why not an existing framework?

Before building Ryn I went through the existing options for desktop .NET with a web frontend. Each is good at what it does, but none gave me what I wanted: Tauri's ergonomics (native webviews, tiny binaries, a real plugin and capability model, a scaffolding CLI) without leaving C#.

- **[Tauri](https://tauri.app/):** the inspiration, and a great tool. The catch is the backend is Rust. Ryn exists so a .NET team can get the Tauri experience without rewriting their backend in another language.
- **[Photino](https://www.tryphotino.io/):** the closest .NET option, a thin wrapper over the same native webviews. It's deliberately minimal, with no plugin system, no capability-based security, no IPC source generator, and no CLI or project scaffolding. Ryn adds those on top of the same idea.
- **[Electron.NET](https://github.com/ElectronNET/Electron.NET) and [CefSharp](https://github.com/cefsharp/CefSharp):** both bundle Chromium, so apps start around 100 MB and can't use NativeAOT. Ryn uses the OS's own webview (WebView2 / WKWebView / WebKitGTK) and ships ~5 MB AOT binaries.
- **.NET MAUI Blazor Hybrid:** Microsoft's official answer, but it pulls in the whole MAUI stack and a XAML host shell. It's heavy, mobile-first, and doesn't give you a plain "bring your own HTML/CSS/JS" frontend. Ryn is desktop-only and much lighter.
- **[Avalonia](https://avaloniaui.net/) and [Uno Platform](https://platform.uno/):** both are solid, but they're XAML frameworks that render their own controls rather than host a web frontend. If you want to use HTML/CSS/JS and the front-end tools you already know, that's a different model.

None of them gave me Tauri-style ergonomics on a native webview, with NativeAOT and a real security model, in C#. So I built Ryn.

### At a glance

How Ryn compares on the axes that matter for a small, native, web-UI desktop app. Cells reflect Ryn's current alpha state, not a future roadmap.

| | Ryn | Tauri v2 | Photino | Electron.NET | MAUI Blazor Hybrid |
|---|:---:|:---:|:---:|:---:|:---:|
| Backend language | C# | Rust | C# | C# | C# |
| Frontend | HTML/CSS/JS | HTML/CSS/JS | HTML/CSS/JS | HTML/CSS/JS | Blazor |
| Renderer | OS webview | OS webview | OS webview | bundled Chromium | OS webview |
| Hello-world binary | ~5 MB | ~3–10 MB | ~1 MB wrapper¹ | ~100+ MB | tens of MB |
| NativeAOT | yes | n/a (Rust) | no | no | no |
| First-party plugins | 13 | many | none | none | n/a |
| Capability sandbox | yes (deny-by-default) | yes | no | no | no |
| IPC source generator | yes | n/a | no | no | n/a |
| Scaffold/dev/bundle CLI | yes | yes | no | partial | dotnet |
| Signed auto-updater | yes | yes | no | no | no |
| Multi-window | yes² | yes | yes | yes | limited |
| Embedded browser panes | yes | experimental | no | yes (Chromium) | no |
| Native app menus | yes | yes | partial | yes | yes |
| Global shortcuts | yes | yes | no | yes | no |
| Mobile | no (desktop-only) | yes | no | no | yes |

¹ Photino is a thin wrapper; the deployed size depends on your own .NET app and runtime. The point of the row is the relative weight of the webview layer, not a head-to-head app size.

² Multi-window: the API (open/track/close, per-window IPC) is complete on all platforms. On macOS a window opened after launch may currently paint only its background — a WebKit/saucer first-paint limitation; see [docs/multi-window.md](https://github.com/Yupmoh/Ryn/blob/main/docs/multi-window.md).

These numbers are for orientation, not a benchmark claim; they vary by platform, runtime mode (self-contained vs framework-dependent), and trimming. Ryn's ~5 MB figure is a NativeAOT hello-world on macOS arm64 (a full app pulling in every plugin is ~5.6 MB).

### Non-goals

To keep the comparison honest, Ryn deliberately does **not** try to be some things its peers are:

- **Not a mobile framework.** Ryn is desktop-only (macOS, Windows, Linux). For iOS/Android, use Tauri v2 or MAUI.
- **Not a XAML/native-control UI.** Ryn hosts a web frontend in the OS webview. If you want pixel-identical, control-based rendering, use Avalonia or Uno.
- **Not pixel-perfect cross-platform rendering.** Because each OS uses its own webview engine, rendering can differ subtly between WebKit, WebKitGTK, and Chromium (WebView2).
- **Not a managed-Chromium bundle.** Ryn never ships Chromium; it relies on the OS webview, which is the source of its small size and also means feature support tracks the host OS.
- **Not a Blazor host (yet).** Blazor WebAssembly hosting is under consideration but not implemented; today the frontend is HTML/CSS/JS.

## Status

**Alpha.** Ryn supports macOS (x64 and ARM64), Windows (x64), and Linux (x64 and ARM64). CI builds and tests these targets, including NativeAOT publishing. Desktop integration and feature availability vary by platform as shown below.

### Platform support matrix

Legend: ✅ supported · 🟡 supported with a verification caveat · ⚪ unavailable

| Capability | macOS | Windows | Linux |
|---|:---:|:---:|:---:|
| Window + WebView (saucer) | ✅ | ✅ | ✅ |
| IPC (`ryn://` scheme + local server) | ✅ | ✅ | ✅ |
| FileSystem plugin | ✅ | ✅ | ✅ |
| Dialogs / file pickers | ✅ (osascript) | ✅ (PowerShell+WinForms) | ✅ (zenity/kdialog) |
| Clipboard (text) | ✅ | ✅ | ✅ (X11 via xclip, Wayland via wl-clipboard) |
| Clipboard (image) | ✅ | ✅ | ✅ |
| Notifications | ✅ | ✅ | 🟡 (activation needs end-to-end verification) |
| Audio playback | ✅ | ✅ | ✅ |
| Shell / PTY | ✅ | ✅ | ✅ |
| Tray icon | ✅ | ✅ | ✅ (menu-only; no icon-click event) |
| Menu bar | ✅ | ✅ (accelerators display-only) | ⚪ |
| App badge | ✅ (Dock) | ✅ (taskbar overlay) | ⚪ |
| Global shortcuts | ✅ | ✅ | ⚪ |
| WebView panes (embedded browser) | ✅ | ✅ (CSS zoom) | ✅ (CSS zoom) |
| Pane extras (find, screenshot, downloads, crash recovery, suspend) | ✅ | ✅ (+ CDP passthrough) | ✅ |
| Custom title bars (`data-webview-*`) | ✅ | ✅ | ✅ |
| Window backdrop (blur / acrylic / mica) | ✅ (vibrancy) | ✅ (acrylic/mica) | ⚪ (degrades to solid) |
| Auto-updater (signed) | ✅ | ✅ | ✅ |
| NativeAOT publish | ✅ | ✅ | ✅ |

Native release assets cover `osx-arm64`, `osx-x64`, `linux-x64`, `linux-arm64`, and `win-x64`. CI coverage does not imply that every desktop interaction has been manually verified on every target.

## Installation

### Option 1: NuGet Packages (recommended)

```bash
dotnet new console -n MyApp
cd MyApp
dotnet add package Ryn
```

The `Ryn` package bundles the whole framework in a single reference: `Ryn.Core`, `Ryn.Callbacks` (with the `[RynCallback]` source generator), `Ryn.Ipc` (with the `[RynCommand]` source generator), and `Ryn.Interop` (with the native webview libraries). The individual packages are also published if you'd rather reference them one at a time.

> **Windows:** the default `dotnet new console` template emits top-level statements with an implicit MTA entry point, which WebView2 cannot use. Replace `Program.cs` with an explicit `[STAThread] static void Main()` (see [Windows requirements](#windows-requirements)) or scaffold with `ryn new`, which generates a Windows-safe entry point for you. On macOS and Linux either shape works.

Add plugins as needed:

```bash
dotnet add package Ryn.Plugins.FileSystem
dotnet add package Ryn.Plugins.Store
dotnet add package Ryn.Plugins.Http
dotnet add package Ryn.Plugins.Dialog
dotnet add package Ryn.Plugins.Clipboard
dotnet add package Ryn.Plugins.Shell
dotnet add package Ryn.Plugins.Sidecar
dotnet add package Ryn.Plugins.Notification
dotnet add package Ryn.Plugins.Audio
dotnet add package Ryn.Plugins.Tray
dotnet add package Ryn.Plugins.MenuBar
dotnet add package Ryn.Plugins.Badge
dotnet add package Ryn.Plugins.GlobalShortcut
dotnet add package Ryn.Plugins.WebViewPane
dotnet add package Ryn.Plugins.Updater
```

Install the CLI tool:

```bash
dotnet tool install -g Ryn.Cli
```

### Option 2: Build from Source

Requires the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) (the packages still target `net10.0`), Git, and [GitHub CLI](https://cli.github.com/) (`gh`).

**macOS:**
```bash
git clone --recursive https://github.com/Yupmoh/Ryn.git
cd Ryn
bash build/download-native.sh         # downloads prebuilt saucer libs
dotnet build Ryn.slnx
dotnet test Ryn.slnx
dotnet run --project samples/Showcase  # run the demo app
```

**Windows:**
```powershell
git clone --recursive https://github.com/Yupmoh/Ryn.git
cd Ryn
.\build\download-native.ps1           # downloads prebuilt saucer libs
dotnet build Ryn.slnx
dotnet test Ryn.slnx
dotnet run --project samples\Showcase
```

**Linux:**
```bash
git clone --recursive https://github.com/Yupmoh/Ryn.git
cd Ryn
sudo apt-get install libwebkitgtk-6.0-dev  # Ubuntu/Debian
bash build/download-native.sh
dotnet build Ryn.slnx
dotnet run --project samples/Showcase
```

To build native saucer libs from source (requires cmake + ninja):
```bash
bash build/build-native.sh
```

Check your environment with `ryn doctor` (or `dotnet run --project src/Ryn.Cli -- doctor` from source).

## Creating an App

### With the CLI

```bash
ryn new MyApp
cd MyApp
ryn dev
```

```bash
ryn new MyApp --template react   # or vue, svelte, vite; an interactive picker runs in a terminal
cd MyApp/frontend && npm install
cd ..
ryn dev
```

Or from source:
```bash
dotnet run --project src/Ryn.Cli -- new MyApp
cd MyApp
dotnet run
```

When run from within the Ryn source tree, `ryn new` generates project references. Otherwise it uses NuGet package references. The generated app includes a sample IPC command, a dark-themed HTML frontend, and a `ryn.json` capability file.

### Content serving

Ryn serves frontend files via the `ryn://` custom scheme, keeping everything same-origin with IPC (no CORS issues). There are three ways to provide content:

```csharp
// Option 1 (ContentDirectory): serve files from disk, recommended for dev
opts.ContentDirectory = Path.Combine(AppContext.BaseDirectory, "wwwroot");

// Option 2 (Html): inline HTML string
opts.Html = "<html>...</html>";

// Option 3 (Url): external URL, e.g. a Vite dev server
opts.Url = new Uri("http://localhost:5173");
```

With `ContentDirectory`, built-in file I/O runs off the scheme callback thread. Custom and built-in range responses materialize the selected response/range into Saucer's contiguous stash before native acceptance; this is not zero-copy. Ranges return only the requested bytes (`206`), bounding materialized memory for partial loads.

Declare custom schemes and attach handlers before initial navigation:

```csharp
var app = RynApplication.CreateBuilder()
    .ConfigureOptions(opts => opts.Url = new Uri("myapp://app/index.html"))
    .ConfigureCustomScheme("myapp", request =>
        ValueTask.FromResult(RynSchemeResponse.Ok("<h1>Hello</h1>"u8.ToArray(), "text/html")))
    .Build();
```

`ConfigureCustomScheme` rejects the reserved `ryn` scheme. `RynOptions.MaxRequestBodyBytes` (32 MiB default) bounds local-server request bodies, and `RynOptions.IpcCommandTimeout` (30 seconds default) controls how long JavaScript IPC waits for a host response.

### Windows requirements

On Windows, the entry point **must** use `[STAThread]` with a synchronous `Main` method. Without it, WebView2 initialization deadlocks silently. Ryn detects this at runtime and throws a clear error.

```csharp
public static class Program
{
    [System.STAThread]
    public static void Main()
    {
        var app = RynApplication.CreateBuilder()
            // ...
            .Build();

        app.Run(); // synchronous, blocks until the window closes
    }
}
```

Do **not** use `async Task Main` or top-level statements on Windows. Both default to MTA, which is incompatible with WebView2's COM requirements.

### How IPC works

Mark C# methods with `[RynCommand]`. The source generator builds the dispatch tables at compile time:

```csharp
using Ryn.Ipc;

public static class MyCommands
{
    [RynCommand("app.greet")]
    public static string Greet(string name) => $"Hello, {name}!";

    [RynCommand("app.add")]
    public static int Add(int a, int b) => a + b;
}
```

Call them from JavaScript:

```javascript
const greeting = await window.__ryn.invoke('app.greet', { name: 'World' });
const sum = await window.__ryn.invoke('app.add', { a: 2, b: 3 });
```

Every command name is plugin-prefixed (`app.*` for your own commands, `fs.*`, `clipboard.*`, etc. for plugins) so capabilities can grant or deny by prefix.

Supported parameter/return types: `int`, `long`, `float`, `double`, `bool`, `string`, `JsonElement`, primitive arrays (`int[]`, `string[]`), nullable types (`int?`), and complex DTOs via `[RynJsonContext]`.

### Handling webview navigation

Use source-generated callbacks when the host needs to inspect or block top-level webview navigation. Register the callback dispatcher and each generated handler group with DI:

```csharp
using Ryn.Callbacks;
using Ryn.Core;

public static class NavigationCallbacks
{
    [RynCallback(RynCallbackKind.WebViewNavigating)]
    public static NavigationDecision OnNavigating(WebViewNavigatingContext context)
    {
        return context.Url.Scheme is "ryn" or "https"
            ? NavigationDecision.Allow
            : NavigationDecision.Block;
    }

    [RynCallback(RynCallbackKind.WebViewNavigated)]
    public static void OnNavigated(WebViewNavigatedContext context)
    {
        Console.WriteLine($"Navigated to {context.Url}");
    }
}
```

```csharp
services.AddRynCallbacks();
services.AddNavigationCallbacks();
```

Callbacks are synchronous because Saucer requires the `WebViewNavigating` policy before its native callback returns. Multiple handler groups run in DI registration order; the first `Block` decision stops dispatch, while `WebViewNavigated` notifies every group. A `[RynCallback]` class does nothing until its generated `Add<ClassName>()` is registered; Ryn logs a warning when `AddRynCallbacks()` finds no group at all.

The same callback kinds also cover the webview lifecycle: `WebViewDomReady` (the page's DOM can run scripts), `WebViewLoadStateChanged` (main-frame load started or finished, with the URL), and `WebViewPermissionRequested` (camera, microphone, geolocation, notifications, …, decided synchronously). Every context carries the `Window` whose webview raised it:

```csharp
public static class LifecycleCallbacks
{
    [RynCallback(RynCallbackKind.WebViewDomReady)]
    public static void OnDomReady(WebViewDomReadyContext context) { }

    [RynCallback(RynCallbackKind.WebViewLoadStateChanged)]
    public static void OnLoad(WebViewLoadStateChangedContext context) { }

    [RynCallback(RynCallbackKind.WebViewPermissionRequested)]
    public static WebViewPermissionDecision OnPermission(WebViewPermissionRequestedContext context) =>
        // context.Permission is a flags set (AudioCapture, VideoCapture, Geolocation, Notifications, …);
        // context.Origin is the requesting page's origin.
        WebViewPermissionDecision.Deny;
}
```

```csharp
services.AddLifecycleCallbacks();
```

Once a registered group declares a `WebViewPermissionRequested` callback, Ryn decides every permission request: the first `Deny` wins, a callback that throws denies, and a request is granted only when a callback grants it. Without one, the engine default applies: WKWebView and WebKitGTK deny (WebKitGTK allows pointer lock), and WebView2 shows its own prompt. On macOS, WebKit asks the system for camera and microphone access before your callback runs, and a bundled app needs `NSCameraUsageDescription` and `NSMicrophoneUsageDescription`, which `ryn bundle` doesn't write yet; see [getting started](docs/getting-started.md#observe-webview-lifecycle-and-decide-permissions).

### Security with ryn.json

Control what the frontend can access:

```json
{
  "capabilities": {
    "app": true,
    "fs": {
      "allow": ["readTextFile", "readDir"],
      "scope": ["$APP_DATA"]
    },
    "shell": {
      "allow": ["execute"],
      "scopedCommands": [
        { "name": "git", "args": ["status"] }
      ]
    },
    "clipboard": true,
    "notification": true
  }
}
```

`"app": true` grants your own `app.*` commands; plugins are granted by their prefix. The shell plugin uses `scopedCommands` (argv templates) rather than a bare binary list, so each allowed argument is matched by an exact literal or a regex `validator`.

A present `ryn.json` denies every command by default; only what you list is allowed. A **missing** `ryn.json` depends on the build: a **Debug** build falls back to allow-all for local convenience, while a **Release** build **fails closed and denies everything** (and logs a one-time startup warning) so a mis-deployed app never ships wide open. Always ship a `ryn.json`. Empty `scope: []` or `commands: []` = explicit deny-all. See [SECURITY.md](https://github.com/Yupmoh/Ryn/blob/main/SECURITY.md) for the full model.

For a frontend that changes origin while a window is open, authorize the replacement origin in host code before navigating:

```csharp
window.AuthorizeIpcOrigin("http://localhost:5174");
await window.NavigateAsync(new Uri("http://localhost:5174"));
window.RevokeIpcOrigin("http://localhost:5173");
```

These APIs apply to windows using a local HTTP IPC server. New documents receive the authenticated bridge only when their origin is trusted. Revocation rejects subsequent IPC requests; it does not cancel in-flight commands or erase scripts already loaded. See [the security architecture](https://github.com/Yupmoh/Ryn/blob/main/docs/architecture.md#cors-origin-validation) for transport details.

## Bundling for Distribution

```bash
dotnet run --project src/Ryn.Cli -- bundle
```

Options:
- `--aot`: enable NativeAOT publishing
- `--self-contained`: include the .NET runtime
- `--icon path/to/icon.png`: override the app icon (a PNG is auto-converted to `.icns` on macOS / `.ico` on Windows; an `.icns`/`.ico` is used as-is)
- `--sign "Developer ID Application: ..."`: code sign with hardened runtime + secure timestamp (macOS)
- `--entitlements path/to.entitlements`: entitlements applied while signing (macOS)
- `--notarize`: submit for Apple notarization (macOS; uses `--notary-profile`, default `notarize`)
- `--dmg`: also produce a compressed `.dmg` disk image (macOS)
- `--version 1.0.0`: set the bundle version

When no icon is supplied (via `--icon` or `ryn.json` → `bundle.icon`), the bundle is branded with the Ryn default icon: a real dock icon (`AppIcon.icns`) on macOS, an `.ico` on Windows, and a hicolor PNG on Linux.

Output:
- **macOS**: `.app` bundle with Info.plist and `AppIcon.icns`
- **Windows**: Self-contained folder with executable + WiX `.wxs`
- **Linux**: AppDir structure (use [appimagetool](https://appimage.github.io/) to create an AppImage)

## Sample Apps

| Sample | Description | Run |
|--------|-------------|-----|
| [HelloWindow](https://github.com/Yupmoh/Ryn/tree/main/samples/HelloWindow) | Minimal IPC demo | `dotnet run --project samples/HelloWindow` |
| [Showcase](https://github.com/Yupmoh/Ryn/tree/main/samples/Showcase) | Full-featured demo with all plugins | `dotnet run --project samples/Showcase` |
| [ViteApp](https://github.com/Yupmoh/Ryn/tree/main/samples/ViteApp) | URL-backed frontend for Vite dev servers | `dotnet run --project samples/ViteApp` |
| [TerminalApp](https://github.com/Yupmoh/Ryn/tree/main/samples/TerminalApp) | xterm.js terminal on the acknowledged `terminal.*` API with flow control, resize ownership, checkpoints, and live metrics | `dotnet run --project samples/TerminalApp` |
| [FileManager](https://github.com/Yupmoh/Ryn/tree/main/samples/FileManager) | File browser with breadcrumb nav and preview | `dotnet run --project samples/FileManager` |
| [MarkdownEditor](https://github.com/Yupmoh/Ryn/tree/main/samples/MarkdownEditor) | Split-pane editor with live preview and native dialogs | `dotnet run --project samples/MarkdownEditor` |
| [VueApp](https://github.com/Yupmoh/Ryn/tree/main/samples/VueApp) | Vue 3 + Vite frontend with typed IPC | `dotnet run --project samples/VueApp` |
| [MultiWindow](https://github.com/Yupmoh/Ryn/tree/main/samples/MultiWindow) | Multiple windows with per-window IPC | `dotnet run --project samples/MultiWindow` |
| [DevKit](https://github.com/Yupmoh/Ryn/tree/main/samples/DevKit) | Developer toolkit exercising every Ryn capability | `dotnet run --project samples/DevKit` |

## Project Structure

```
src/
  Ryn                  Bundle package: Core + Callbacks + Ipc + Interop in one PackageReference
  Ryn.Core             Window management, app lifecycle, configuration, events
  Ryn.Callbacks        Source-generated native webview callback routing
  Ryn.Interop          Auto-generated saucer C bindings via ClangSharp
  Ryn.Ipc              JS <> C# IPC bridge, source generator, capabilities, observability
  Ryn.Cli              CLI: new, dev, build, bundle, doctor, updater keygen
samples/               9 example applications
templates/             dotnet new template pack
tests/                 Unit, integration, CLI, and package verification suites
benchmarks/            BenchmarkDotNet suites (IPC, marshaling, JSON, escaping)
docs/
  getting-started.md   Walkthrough from install to bundle
  architecture.md      IPC pipeline, threading model, security internals
  capabilities.md      Canonical ryn.json capability schema reference
  plugin-authoring.md  Guide for writing Ryn plugins
  vite-integration.md  Using Vite and TypeScript with Ryn
  dev-loop.md          ryn dev: in-place reload, dev servers, framework targeting
  custom-title-bars.md Frameless title bars: data-webview-* contract and window controls
  multi-window.md      Opening and managing multiple windows
  webview-panes.md     Embedded browser panes: layout, sessions, lifecycle, downloads
  window-backdrop.md   Backdrop materials: vibrancy, acrylic, mica
  notifications.md     Notifications and activation events
  gpu-rendering.md     GPU/WebGL behavior per platform webview
  accessibility-and-i18n.md  Current a11y / i18n stance
  ROADMAP.md           Planned work beyond the current alpha
```

## Documentation

- [Getting Started](https://github.com/Yupmoh/Ryn/blob/main/docs/getting-started.md): full walkthrough from install to bundle
- [Architecture](https://github.com/Yupmoh/Ryn/blob/main/docs/architecture.md): the IPC pipeline, threading model, and security internals
- [Security Model](https://github.com/Yupmoh/Ryn/blob/main/SECURITY.md): the trust boundary, capabilities, and the shell/updater hardening
- [Capabilities Reference](https://github.com/Yupmoh/Ryn/blob/main/docs/capabilities.md): the canonical `ryn.json` schema
- [Plugin Authoring](https://github.com/Yupmoh/Ryn/blob/main/docs/plugin-authoring.md): writing Ryn plugins with commands, options, DI, and events
- [Vite Integration](https://github.com/Yupmoh/Ryn/blob/main/docs/vite-integration.md): using Vite and TypeScript with Ryn
- [Dev Loop](https://github.com/Yupmoh/Ryn/blob/main/docs/dev-loop.md): `ryn dev` in-place page reload, auto-started dev servers, and framework targeting
- [Custom Title Bars](https://github.com/Yupmoh/Ryn/blob/main/docs/custom-title-bars.md): frameless title bars, the `data-webview-*` contract, and window controls
- [Multi-window](https://github.com/Yupmoh/Ryn/blob/main/docs/multi-window.md): opening and managing multiple windows
- [Desktop Integration](https://github.com/Yupmoh/Ryn/blob/main/docs/desktop-integration.md): single-instance and launch-at-login (autostart)
- [WebView Panes](https://github.com/Yupmoh/Ryn/blob/main/docs/webview-panes.md): embedded browser panes — layout, sessions, find/screenshot/downloads, lifecycle
- [Window Backdrop](https://github.com/Yupmoh/Ryn/blob/main/docs/window-backdrop.md): translucent backdrop materials (vibrancy / acrylic / mica)
- [Notifications](https://github.com/Yupmoh/Ryn/blob/main/docs/notifications.md): sending notifications and handling activation events
- [GPU Rendering](https://github.com/Yupmoh/Ryn/blob/main/docs/gpu-rendering.md): WebGL and GPU behavior across the platform webviews
- [Accessibility & Internationalization](https://github.com/Yupmoh/Ryn/blob/main/docs/accessibility-and-i18n.md): the current a11y / i18n stance
- [Roadmap](https://github.com/Yupmoh/Ryn/blob/main/docs/ROADMAP.md): planned capabilities beyond the current alpha
- [Third-Party Notices](https://github.com/Yupmoh/Ryn/blob/main/THIRD-PARTY-NOTICES.md): licenses for the native libraries Ryn redistributes

## Author

Ryn is designed, built, and maintained by **[Moh](https://github.com/Yupmoh)**. It started as a one-person effort to bring the Tauri developer experience to .NET, and it's still mostly solo-maintained. If Ryn is useful to you, a star on the repo helps. Contributions are welcome too; see [CONTRIBUTING.md](https://github.com/Yupmoh/Ryn/blob/main/CONTRIBUTING.md).

## Acknowledgements

Ryn builds on [**saucer**](https://github.com/saucer/saucer), the C++ webview library whose C bindings it wraps for native windows and webviews. Thanks also to the .NET, ClangSharp, and NativeAOT teams.

## License

[MIT](https://github.com/Yupmoh/Ryn/blob/main/LICENSE) © [Moh](https://github.com/Yupmoh)
