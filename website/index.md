# Ryn: Rich Yet Native

A lightweight, cross-platform .NET framework for building desktop apps with web UIs.

Ryn gives .NET developers the Tauri experience without leaving C#: write the UI in HTML, CSS, and JavaScript, the backend in C#, and ship a small **NativeAOT** binary that runs on the operating system's own webview (WebView2 on Windows, WKWebView on macOS, WebKitGTK on Linux). No bundled Chromium.

```bash
dotnet tool install -g Ryn.Cli
ryn new MyApp
cd MyApp && ryn dev
```

## Start here

- [Getting Started](../docs/getting-started.md): install, scaffold your first app, run it, bundle it.
- [Capabilities (`ryn.json`)](../docs/capabilities.md): the deny-by-default permission model every app ships with.
- [Why Ryn?](../README.md): how Ryn compares to Tauri, Photino, Electron.NET, and MAUI.

## Guides

| Guide | What it covers |
|-------|----------------|
| [Multi-window](../docs/multi-window.md) | One event loop, many `RynWindow`s, per-window IPC. |
| [Dev loop](../docs/dev-loop.md) | `ryn dev` rebuilds, reloads in place, and can start your frontend dev server. |
| [Store](../docs/store.md) | Persistent JSON key-value settings with change events. |
| [HTTP fetch](../docs/http.md) | Scoped, SSRF-guarded `http.fetch` for calling remote APIs from the page. |
| [Desktop integration](../docs/desktop-integration.md) | Single-instance apps and launch at login (`Ryn.Plugins.Autostart`). |
| [WebView panes](../docs/webview-panes.md) | Real embedded browser panes inside your window. |
| [Custom title bars](../docs/custom-title-bars.md) | Overlay title bars, drag regions, traffic lights. |
| [Window backdrop](../docs/window-backdrop.md) | Blur / acrylic / mica materials. |
| [Notifications](../docs/notifications.md) | Native notifications and click activation. |
| [Vite integration](../docs/vite-integration.md) | Hot-frontend loops with the Vite dev server. |
| [GPU rendering](../docs/gpu-rendering.md) | Smooth canvas/WebGL surfaces in the native webview. |
| [Accessibility & i18n](../docs/accessibility-and-i18n.md) | Current a11y and localization support. |
| [Architecture deep dive](../docs/architecture.md) | Layer stack, IPC pipeline, source generators, security model. |
| [Plugin authoring](../docs/plugin-authoring.md) | Build your own `Ryn.Plugins.*` plugin. |
| [Roadmap](../docs/ROADMAP.md) | What is delivered and what is planned. |

## Reference

- [API Reference](xref:Ryn): generated from the XML doc comments of the `Ryn.*` assemblies.
- [`window.__ryn` JS API](js-api.md): every function the injected bridge exposes to your frontend.
- [Plugin commands](commands/index.md): per-plugin capability reference generated from `[RynCommand]` attributes.
- [`ryn.json` JSON Schema](schema/ryn.schema.json): editor autocomplete for your capability file.
- [Security policy](../SECURITY.md): threat model and how to report vulnerabilities.
