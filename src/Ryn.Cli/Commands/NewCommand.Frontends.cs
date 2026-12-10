namespace Ryn.Cli.Commands;

/// <summary>
/// Frontend scaffold choices for <c>ryn new</c>. <see cref="Plain"/> is the historical default
/// (static HTML in <c>wwwroot</c>); every other value scaffolds a Vite-based TypeScript frontend
/// whose build outputs into <c>wwwroot</c> so today's <c>ryn dev</c> / <c>ryn build</c> work unchanged.
/// </summary>
internal enum FrontendTemplate
{
    /// <summary>The default: a single static <c>wwwroot/index.html</c>, no Node toolchain.</summary>
    Plain,

    /// <summary>Vanilla TypeScript + Vite (the pre-existing <c>--vite</c> scaffold).</summary>
    Vite,

    /// <summary>React 19 + Vite + TypeScript.</summary>
    React,

    /// <summary>Vue 3 + Vite + TypeScript (SFCs, vue-tsc typecheck).</summary>
    Vue,

    /// <summary>Svelte 5 (runes) + Vite + TypeScript.</summary>
    Svelte,
}

// Second half of `ryn new`'s frontend scaffolding: template resolution, the interactive picker, and
// the React/Vue/Svelte generators. (The plain-HTML and vanilla-Vite generators live in NewCommand.cs.)
//
// JSX, Svelte expressions, and Vue mustaches all use braces that collide with raw interpolated-string
// syntax, so the framework templates are written as NON-interpolated raw strings plus an explicit
// project-name token substituted at write time — the same pattern the dotnet-new template pack uses
// for its RYN_PACKAGE_VERSION placeholder. This keeps the generated files verbatim-reviewable.
internal static partial class NewCommand
{
    /// <summary>Project-name placeholder inside the non-interpolated framework template strings.</summary>
    private const string NameToken = "__RYN_PROJECT_NAME__";

    /// <summary>Entry-module placeholder inside the shared framework index.html template.</summary>
    private const string EntryToken = "__RYN_ENTRY__";

    /// <summary>
    /// Parses a <c>--template</c> value (case-insensitive) into a <see cref="FrontendTemplate"/>.
    /// Returns false for anything unrecognized, so an unknown name is an error rather than a
    /// silently-different scaffold.
    /// </summary>
    internal static bool TryParseTemplateName(string value, out FrontendTemplate template)
    {
        // ToUpperInvariant (not ToLower) keeps CA1308 quiet; matching is ordinal and case-insensitive.
        switch (value.ToUpperInvariant())
        {
            case "PLAIN": template = FrontendTemplate.Plain; return true;
            case "VITE": template = FrontendTemplate.Vite; return true;
            case "REACT": template = FrontendTemplate.React; return true;
            case "VUE": template = FrontendTemplate.Vue; return true;
            case "SVELTE": template = FrontendTemplate.Svelte; return true;
            default: template = FrontendTemplate.Plain; return false;
        }
    }

    /// <summary>
    /// Resolves one interactive picker entry (a menu number 1-5 or a template name). Returns false
    /// for input that should re-prompt. Empty input never reaches here; the caller treats it as the
    /// plain default.
    /// </summary>
    internal static bool TryResolveTemplateChoice(string input, out FrontendTemplate template)
    {
        // Menu numbers map onto the picker order; anything else parses like a --template value.
        var byNumber = input.Length == 1 && char.IsAsciiDigit(input[0])
            ? input[0] switch
            {
                '1' => "plain",
                '2' => "vite",
                '3' => "react",
                '4' => "vue",
                '5' => "svelte",
                _ => null,
            }
            : null;

        return TryParseTemplateName(byNumber ?? input, out template);
    }

    /// <summary>
    /// Interactive template picker. Only called when stdin is an interactive terminal and no
    /// --template/--vite flag was given. Pressing enter accepts the plain default, so the
    /// historical non-interactive behavior stays one keystroke away.
    /// </summary>
    private static FrontendTemplate PromptForTemplate()
    {
        Console.WriteLine();
        Console.WriteLine("Choose a frontend template (press enter for plain):");
        Console.WriteLine("  1. plain   HTML + vanilla JS");
        Console.WriteLine("  2. vite    Vite + TypeScript");
        Console.WriteLine("  3. react   Vite + React + TypeScript");
        Console.WriteLine("  4. vue     Vite + Vue + TypeScript");
        Console.WriteLine("  5. svelte  Vite + Svelte + TypeScript");
        Console.Write("> ");

        while (true)
        {
            var line = Console.ReadLine();
            if (line is null || string.IsNullOrWhiteSpace(line))
                return FrontendTemplate.Plain;

            if (TryResolveTemplateChoice(line.Trim(), out var template))
                return template;

            Console.Write("Enter 1-5 or a template name (plain, vite, react, vue, svelte): ");
        }
    }

    /// <summary>Short human name for the "Created &lt;X&gt; frontend" progress line.</summary>
    internal static string DescribeTemplate(FrontendTemplate template) => template switch
    {
        FrontendTemplate.Vite => "Vite",
        FrontendTemplate.React => "React",
        FrontendTemplate.Vue => "Vue",
        FrontendTemplate.Svelte => "Svelte",
        _ => "plain HTML",
    };

#pragma warning disable CA1308 // npm package names require lowercase by convention (same as GetVitePackageJson)
    /// <summary>Writes a non-interpolated framework template with the name token substituted.</summary>
    private static string WithName(string content, string name) =>
        content.Replace(NameToken, name, StringComparison.Ordinal);

    /// <summary>Same as <see cref="WithName"/> for the lowercase npm package name.</summary>
    private static string WithLowerName(string content, string name) =>
        content.Replace(NameToken, name.ToLowerInvariant(), StringComparison.Ordinal);
#pragma warning restore CA1308

    /// <summary>
    /// Dispatches the Vite-family frontend scaffolds. Every variant keeps the same on-disk shape
    /// (a <c>frontend/</c> Vite project building into <c>../wwwroot</c>), so <c>ryn dev</c>'s
    /// Vite detection and <c>ryn build</c> work identically for all of them.
    /// </summary>
    private static void ScaffoldFrontend(string targetDir, string name, FrontendTemplate template)
    {
        switch (template)
        {
            case FrontendTemplate.Vite:
                ScaffoldViteFrontend(targetDir, name);
                break;
            case FrontendTemplate.React:
                ScaffoldReactFrontend(targetDir, name);
                break;
            case FrontendTemplate.Vue:
                ScaffoldVueFrontend(targetDir, name);
                break;
            case FrontendTemplate.Svelte:
                ScaffoldSvelteFrontend(targetDir, name);
                break;
        }
    }

    private static void ScaffoldReactFrontend(string targetDir, string name)
    {
        var frontendDir = Path.Combine(targetDir, "frontend");
        var srcDir = Path.Combine(frontendDir, "src");

        Directory.CreateDirectory(frontendDir);
        Directory.CreateDirectory(srcDir);

        File.WriteAllText(Path.Combine(frontendDir, "package.json"), WithLowerName(GetReactPackageJson(), name));
        File.WriteAllText(Path.Combine(frontendDir, "vite.config.ts"), GetReactViteConfig());
        File.WriteAllText(Path.Combine(frontendDir, "tsconfig.json"), GetReactTsConfig());
        File.WriteAllText(Path.Combine(frontendDir, "index.html"), WithName(GetFrameworkIndexHtml("main.tsx"), name));
        File.WriteAllText(Path.Combine(srcDir, "main.tsx"), GetReactMainTs());
        File.WriteAllText(Path.Combine(srcDir, "App.tsx"), WithName(GetReactAppTsx(), name));
        File.WriteAllText(Path.Combine(srcDir, "ryn.d.ts"), GetFrameworkRynDts());
    }

    private static void ScaffoldVueFrontend(string targetDir, string name)
    {
        var frontendDir = Path.Combine(targetDir, "frontend");
        var srcDir = Path.Combine(frontendDir, "src");
        var scriptsDir = Path.Combine(frontendDir, "scripts");

        Directory.CreateDirectory(frontendDir);
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(scriptsDir);

        File.WriteAllText(Path.Combine(frontendDir, "package.json"), WithLowerName(GetVuePackageJson(), name));
        File.WriteAllText(Path.Combine(frontendDir, "vite.config.ts"), GetVueViteConfig());
        File.WriteAllText(Path.Combine(frontendDir, "tsconfig.json"), GetVueTsConfig());
        File.WriteAllText(Path.Combine(frontendDir, "index.html"), WithName(GetFrameworkIndexHtml("main.ts"), name));
        File.WriteAllText(Path.Combine(frontendDir, "scripts", "vue-tsc.cjs"), GetVueTscShim());
        File.WriteAllText(Path.Combine(srcDir, "main.ts"), GetVueMainTs());
        File.WriteAllText(Path.Combine(srcDir, "App.vue"), WithName(GetVueAppSfc(), name));
        File.WriteAllText(Path.Combine(srcDir, "ryn.d.ts"), GetVueRynDts());
    }

    private static void ScaffoldSvelteFrontend(string targetDir, string name)
    {
        var frontendDir = Path.Combine(targetDir, "frontend");
        var srcDir = Path.Combine(frontendDir, "src");

        Directory.CreateDirectory(frontendDir);
        Directory.CreateDirectory(srcDir);

        File.WriteAllText(Path.Combine(frontendDir, "package.json"), WithLowerName(GetSveltePackageJson(), name));
        File.WriteAllText(Path.Combine(frontendDir, "vite.config.ts"), GetSvelteViteConfig());
        File.WriteAllText(Path.Combine(frontendDir, "svelte.config.js"), GetSvelteConfig());
        File.WriteAllText(Path.Combine(frontendDir, "tsconfig.json"), GetSvelteTsConfig());
        File.WriteAllText(Path.Combine(frontendDir, "index.html"), WithName(GetFrameworkIndexHtml("main.ts"), name));
        File.WriteAllText(Path.Combine(srcDir, "main.ts"), GetSvelteMainTs());
        File.WriteAllText(Path.Combine(srcDir, "App.svelte"), WithName(GetSvelteAppSvelte(), name));
        File.WriteAllText(Path.Combine(srcDir, "ryn.d.ts"), GetFrameworkRynDts());
    }

    // ── shared framework files ───────────────────────────────────────────────

    /// <summary>
    /// index.html shared by the React/Vue/Svelte scaffolds; <paramref name="entry"/> is the
    /// framework's module entry under src/.
    /// </summary>
    private static string GetFrameworkIndexHtml(string entry) => """
        <!DOCTYPE html>
        <html lang="en">
        <head>
          <meta charset="UTF-8" />
          <meta name="viewport" content="width=device-width, initial-scale=1.0" />
          <title>__RYN_PROJECT_NAME__</title>
        </head>
        <body>
          <div id="app"></div>
          <script type="module" src="/src/__RYN_ENTRY__"></script>
        </body>
        </html>
        """
        .Replace(EntryToken, entry, StringComparison.Ordinal);

    /// <summary>
    /// Typed declarations for the <c>window.__ryn</c> bridge Ryn injects into every page it loads.
    /// Kept in sync with the bridge implementation in Ryn.Core (RynWebView.BuildBridgeScript):
    /// <c>invoke</c> posts a command and resolves with the C# return value (or rejects on IPC
    /// timeout/error); <c>on</c>/<c>off</c> manage client-side event subscriptions delivered via the
    /// host-driven <c>_emit</c> (e.g. the <c>fileDrop</c> event). <c>_emit</c>/<c>_ipcBase</c>/the
    /// host-driven <c>eval</c> are implementation details, not page API, so they are not declared.
    /// </summary>
    private static string GetFrameworkRynDts() => """
        /// <reference types="vite/client" />

        /**
         * Typed declarations for the `window.__ryn` bridge that Ryn injects into every page it loads.
         * The runtime implementation lives in Ryn.Core (RynWebView.BuildBridgeScript).
         */
        interface RynBridge {
          invoke(command: string, args?: Record<string, unknown>): Promise<unknown>
          on(event: string, callback: (data: unknown) => void): void
          off(event: string, callback: (data: unknown) => void): void
        }

        interface Window {
          __ryn: RynBridge
        }
        """;

    // ── React ────────────────────────────────────────────────────────────────

    private static string GetReactPackageJson() => """
        {
          "name": "__RYN_PROJECT_NAME__",
          "private": true,
          "type": "module",
          "scripts": {
            "dev": "vite",
            "build": "tsc -b && vite build",
            "preview": "vite preview"
          },
          "dependencies": {
            "react": "^19.3.1",
            "react-dom": "^19.3.1"
          },
          "devDependencies": {
            "@types/react": "^19.3.3",
            "@types/react-dom": "^19.3.0",
            "@vitejs/plugin-react": "^6.3.1",
            "typescript": "~7.0.2",
            "vite": "^8.4.2"
          }
        }
        """;

    private static string GetReactViteConfig() => """
        import { defineConfig } from 'vite'
        import react from '@vitejs/plugin-react'

        export default defineConfig({
          plugins: [react()],
          server: {
            port: 5173,
            strictPort: true,
          },
          build: {
            outDir: '../wwwroot',
            emptyOutDir: true,
          },
        })
        """;

    private static string GetReactTsConfig() => """
        {
          "compilerOptions": {
            "target": "ES2022",
            "module": "ESNext",
            "moduleResolution": "bundler",
            "strict": true,
            "jsx": "react-jsx",
            "resolveJsonModule": true,
            "isolatedModules": true,
            "esModuleInterop": true,
            "lib": ["ES2022", "DOM", "DOM.Iterable"],
            "skipLibCheck": true,
            "noEmit": true
          },
          "include": ["src"]
        }
        """;

    private static string GetReactMainTs() => """
        import { StrictMode } from 'react'
        import { createRoot } from 'react-dom/client'
        import { App } from './App'

        createRoot(document.getElementById('app')!).render(
          <StrictMode>
            <App />
          </StrictMode>,
        )
        """;

    private static string GetReactAppTsx() => """
        import { useEffect, useState } from 'react'

        export function App() {
          const [name, setName] = useState('World')
          const [result, setResult] = useState('Click Greet to call C#')

          // Prove the C# bridge on startup: call app.getTime and report what C# returned.
          useEffect(() => {
            void (async () => {
              try {
                const time = (await window.__ryn.invoke('app.getTime')) as string
                console.log(`[ryn] C# time: ${time}`)
              } catch (err) {
                console.error(`[ryn] IPC failed: ${err}`)
              }
            })()
          }, [])

          async function greet() {
            const reply = (await window.__ryn.invoke('app.greet', { name })) as string
            setResult(reply)
          }

          return (
            <main>
              <h1>__RYN_PROJECT_NAME__</h1>
              <p>Built with Ryn + React</p>
              <div className="card">
                <h2>Try IPC</h2>
                <div className="row">
                  <input value={name} onChange={(e) => setName(e.target.value)} placeholder="Your name" />
                  <button onClick={greet}>Greet</button>
                </div>
                <div className="result">{result}</div>
              </div>
            </main>
          )
        }
        """;

    // ── Vue ──────────────────────────────────────────────────────────────────

    // TypeScript 7 (the native-port line) removed the classic compiler API vue-tsc 3.x needs, so the
    // build typechecks .vue SFCs through vue-tsc pointed at @typescript/typescript6 — the same
    // wiring proven in samples/VueApp. Mirrored in scripts/vue-tsc.cjs below.
    private static string GetVuePackageJson() => """
        {
          "name": "__RYN_PROJECT_NAME__",
          "private": true,
          "type": "module",
          "scripts": {
            "dev": "vite",
            "typecheck": "tsc -b && node scripts/vue-tsc.cjs -b",
            "build": "npm run typecheck && vite build",
            "preview": "vite preview"
          },
          "dependencies": {
            "vue": "^3.5.47"
          },
          "devDependencies": {
            "@typescript/typescript6": "^6.0.2",
            "@vitejs/plugin-vue": "^6.1.1",
            "typescript": "~7.0.2",
            "vite": "^8.4.2",
            "vue-tsc": "^3.4.1"
          }
        }
        """;

    private static string GetVueViteConfig() => """
        import { defineConfig } from 'vite'
        import vue from '@vitejs/plugin-vue'

        export default defineConfig({
          plugins: [vue()],
          server: {
            port: 5173,
            strictPort: true,
          },
          build: {
            outDir: '../wwwroot',
            emptyOutDir: true,
          },
        })
        """;

    private static string GetVueTsConfig() => """
        {
          "compilerOptions": {
            "target": "ES2022",
            "module": "ESNext",
            "moduleResolution": "bundler",
            "strict": true,
            "jsx": "preserve",
            "resolveJsonModule": true,
            "isolatedModules": true,
            "esModuleInterop": true,
            "lib": ["ES2022", "DOM", "DOM.Iterable"],
            "skipLibCheck": true,
            "noEmit": true
          },
          "include": ["src/**/*.ts", "src/**/*.vue", "src/ryn.d.ts"]
        }
        """;

    private static string GetVueTscShim() => """
        #!/usr/bin/env node

        const { run } = require('vue-tsc');

        // vue-tsc 3.x requires the classic TypeScript compiler API removed in TypeScript 7.
        run(require.resolve('@typescript/typescript6/lib/tsc'));
        """;

    private static string GetVueMainTs() => """
        import { createApp } from 'vue'
        import App from './App.vue'

        createApp(App).mount('#app')
        """;

    private static string GetVueAppSfc() => """
        <script setup lang="ts">
        import { onMounted, ref } from 'vue'

        const title = '__RYN_PROJECT_NAME__'
        const name = ref('World')
        const result = ref('Click Greet to call C#')

        // Prove the C# bridge on startup: call app.getTime and report what C# returned.
        onMounted(async () => {
          try {
            const time = (await window.__ryn.invoke('app.getTime')) as string
            console.log(`[ryn] C# time: ${time}`)
          } catch (err) {
            console.error(`[ryn] IPC failed: ${err}`)
          }
        })

        async function greet() {
          result.value = (await window.__ryn.invoke('app.greet', { name: name.value })) as string
        }
        </script>

        <template>
          <main>
            <h1>{{ title }}</h1>
            <p>Built with Ryn + Vue</p>
            <div class="card">
              <h2>Try IPC</h2>
              <div class="row">
                <input v-model="name" placeholder="Your name" />
                <button @click="greet">Greet</button>
              </div>
              <div class="result">{{ result }}</div>
            </div>
          </main>
        </template>
        """;

    private static string GetVueRynDts() => """
        /// <reference types="vite/client" />

        // Shim for editors running plain tsc (vue-tsc derives real types from the SFCs).
        declare module '*.vue' {
          import type { DefineComponent } from 'vue'
          const component: DefineComponent<{}, {}, any>
          export default component
        }

        /**
         * Typed declarations for the `window.__ryn` bridge that Ryn injects into every page it loads.
         * The runtime implementation lives in Ryn.Core (RynWebView.BuildBridgeScript).
         */
        interface RynBridge {
          invoke(command: string, args?: Record<string, unknown>): Promise<unknown>
          on(event: string, callback: (data: unknown) => void): void
          off(event: string, callback: (data: unknown) => void): void
        }

        interface Window {
          __ryn: RynBridge
        }
        """;

    // ── Svelte ───────────────────────────────────────────────────────────────

    private static string GetSveltePackageJson() => """
        {
          "name": "__RYN_PROJECT_NAME__",
          "private": true,
          "type": "module",
          "scripts": {
            "dev": "vite",
            "build": "vite build",
            "preview": "vite preview"
          },
          "devDependencies": {
            "@sveltejs/vite-plugin-svelte": "^7.3.3",
            "svelte": "^5.60.2",
            "typescript": "~7.0.2",
            "vite": "^8.4.2"
          }
        }
        """;

    private static string GetSvelteViteConfig() => """
        import { defineConfig } from 'vite'
        import { svelte } from '@sveltejs/vite-plugin-svelte'

        export default defineConfig({
          plugins: [svelte()],
          server: {
            port: 5173,
            strictPort: true,
          },
          build: {
            outDir: '../wwwroot',
            emptyOutDir: true,
          },
        })
        """;

    private static string GetSvelteConfig() => """
        import { vitePreprocess } from '@sveltejs/vite-plugin-svelte'

        export default {
          preprocess: vitePreprocess(),
        }
        """;

    private static string GetSvelteTsConfig() => """
        {
          "compilerOptions": {
            "target": "ES2022",
            "module": "ESNext",
            "moduleResolution": "bundler",
            "strict": true,
            "resolveJsonModule": true,
            "isolatedModules": true,
            "esModuleInterop": true,
            "lib": ["ES2022", "DOM", "DOM.Iterable"],
            "skipLibCheck": true,
            "noEmit": true
          },
          "include": ["src/**/*.ts", "src/**/*.svelte", "src/ryn.d.ts"]
        }
        """;

    private static string GetSvelteMainTs() => """
        import { mount } from 'svelte'
        import App from './App.svelte'

        mount(App, { target: document.getElementById('app')! })
        """;

    private static string GetSvelteAppSvelte() => """
        <script lang="ts">
          import { onMount } from 'svelte'

          let name = $state('World')
          let result = $state('Click Greet to call C#')

          // Prove the C# bridge on startup: call app.getTime and report what C# returned.
          onMount(async () => {
            try {
              const time = (await window.__ryn.invoke('app.getTime')) as string
              console.log(`[ryn] C# time: ${time}`)
            } catch (err) {
              console.error(`[ryn] IPC failed: ${err}`)
            }
          })

          async function greet() {
            result = (await window.__ryn.invoke('app.greet', { name })) as string
          }
        </script>

        <main>
          <h1>__RYN_PROJECT_NAME__</h1>
          <p>Built with Ryn + Svelte</p>
          <div class="card">
            <h2>Try IPC</h2>
            <div class="row">
              <input bind:value={name} placeholder="Your name" />
              <button onclick={greet}>Greet</button>
            </div>
            <div class="result">{result}</div>
          </div>
        </main>
        """;

}
