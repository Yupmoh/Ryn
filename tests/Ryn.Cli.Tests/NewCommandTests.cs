using System.Diagnostics;
using FluentAssertions;
using Xunit;

namespace Ryn.Cli.Tests;

public sealed class NewCommandTests : IDisposable
{
    private readonly string _tempDir;
    private static readonly string CliProjectPath = Path.GetFullPath(
        Path.Combine(FindRepoRoot(), "src", "Ryn.Cli", "Ryn.Cli.csproj"));

    public NewCommandTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "ryn-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); }
            catch (IOException) { /* best effort cleanup */ }
        }
    }

    [Fact]
    public void New_CreatesProjectFiles()
    {
        var projectName = "TestApp";
        var result = RunCli("new", projectName);

        result.ExitCode.Should().Be(0, because: $"CLI should succeed. stderr: {result.StdErr}");

        var projectDir = Path.Combine(_tempDir, projectName);
        Directory.Exists(projectDir).Should().BeTrue("project directory should be created");

        File.Exists(Path.Combine(projectDir, $"{projectName}.csproj")).Should().BeTrue("csproj should exist");
        File.Exists(Path.Combine(projectDir, "Program.cs")).Should().BeTrue("Program.cs should exist");
        File.Exists(Path.Combine(projectDir, "Commands.cs")).Should().BeTrue("Commands.cs should exist");
        File.Exists(Path.Combine(projectDir, "wwwroot", "index.html")).Should().BeTrue("index.html should exist");
        File.Exists(Path.Combine(projectDir, "appsettings.json")).Should().BeTrue("appsettings.json should exist");
        File.Exists(Path.Combine(projectDir, "ryn.json")).Should().BeTrue("ryn.json should exist");
    }

    [Fact]
    public void New_CreatesProjectFiles_WithCorrectContent()
    {
        var projectName = "MyApp";
        var result = RunCli("new", projectName);

        result.ExitCode.Should().Be(0, because: $"CLI should succeed. stderr: {result.StdErr}");

        var projectDir = Path.Combine(_tempDir, projectName);

        // csproj should contain the project name as root namespace
        var csprojContent = File.ReadAllText(Path.Combine(projectDir, $"{projectName}.csproj"));
        csprojContent.Should().Contain($"<RootNamespace>{projectName}</RootNamespace>");
        csprojContent.Should().Contain("<TargetFramework>net10.0</TargetFramework>");
        csprojContent.Should().Contain("<OutputType>Exe</OutputType>");

        // Program.cs should reference the project namespace
        var programContent = File.ReadAllText(Path.Combine(projectDir, "Program.cs"));
        programContent.Should().Contain($"using {projectName};");

        // Commands.cs should use the project namespace
        var commandsContent = File.ReadAllText(Path.Combine(projectDir, "Commands.cs"));
        commandsContent.Should().Contain($"namespace {projectName};");

        // index.html should contain the project name as title
        var htmlContent = File.ReadAllText(Path.Combine(projectDir, "wwwroot", "index.html"));
        htmlContent.Should().Contain($"<title>{projectName}</title>");

        // appsettings.json should contain the project name
        var settingsContent = File.ReadAllText(Path.Combine(projectDir, "appsettings.json"));
        settingsContent.Should().Contain($"\"Title\": \"{projectName}\"");
    }

    [Theory]
    [InlineData("")]
    [InlineData("123invalid")]
    [InlineData("my-app")]
    public void New_InvalidName_ReturnsError(string name)
    {
        var args = string.IsNullOrEmpty(name)
            ? new[] { "new" }
            : new[] { "new", name };

        var result = RunCli(args);

        result.ExitCode.Should().Be(1, because: $"invalid name '{name}' should be rejected");
    }

    // CLI-15: a project name is emitted verbatim as a `namespace`/`using`/`<RootNamespace>` (C# keywords)
    // and as a directory/file name (Windows reserved device names), so both classes of name produce an
    // unusable project and must be rejected up front with a name-validation message. The reserved-name
    // check is case-insensitive ("nul" == "NUL"). Regression for names that previously scaffolded a
    // project that could never compile / could not be created on Windows.
    [Theory]
    [InlineData("class", "keyword")]
    [InlineData("public", "keyword")]
    [InlineData("event", "keyword")]
    [InlineData("CON", "reserved")]
    [InlineData("nul", "reserved")]
    public void New_KeywordOrReservedName_ReturnsErrorWithMessage(string name, string kind)
    {
        var result = RunCli("new", name);

        result.ExitCode.Should().Be(1, because: $"'{name}' is a C# {kind} and cannot be a project name. stderr: {result.StdErr}");

        // The validation message must name the rule that was violated so the failure is actionable.
        var expectedReason = kind == "keyword"
            ? "is a C# keyword"
            : "is a reserved device name";
        result.StdErr.Should().Contain("Invalid project name");
        result.StdErr.Should().Contain(expectedReason);

        // A rejected name must not leave a half-scaffolded project directory behind.
        Directory.Exists(Path.Combine(_tempDir, name)).Should().BeFalse(
            $"a rejected name must not create the '{name}' directory");
    }

    // A project name may be dotted (e.g. "Cove.Gui"): standard .NET, and what `dotnet new -n Cove.Gui`
    // produces. Each '.'-separated segment is validated as its own identifier, so a dotted name that is
    // otherwise valid must scaffold just like a single-identifier name.
    [Theory]
    [InlineData("Cove.Gui")]
    [InlineData("A.B.C")]
    [InlineData("_x.y2")]
    public void New_DottedName_IsAccepted(string name)
    {
        var result = RunCli("new", name);

        result.ExitCode.Should().Be(0, because: $"'{name}' is a valid dotted project name. stderr: {result.StdErr}");
        result.StdErr.Should().NotContain("Invalid project name");
        Directory.Exists(Path.Combine(_tempDir, name)).Should().BeTrue(
            $"directory for '{name}' should exist");
    }

    // Dotted names tighten, not loosen, validation: every single-segment protection still applies, now
    // per '.'-separated segment. Empty segments (leading/trailing '.' or ".."), a segment that is a C#
    // keyword, a segment with a bad start/char, and a first segment that is a Windows reserved device
    // name are all rejected. The single-segment cases (CON, class, 9abc, my-app) are regressions: they
    // must behave exactly as before dotted-name support was added.
    [Theory]
    [InlineData(".Gui")]       // leading dot -> empty first segment
    [InlineData("Cove.")]      // trailing dot -> empty last segment
    [InlineData("Cove..Gui")]  // consecutive dots -> empty middle segment
    [InlineData("Cove.class")] // a segment is a C# keyword -> not a valid namespace component
    [InlineData("9abc.Gui")]   // a segment must start with a letter or underscore
    [InlineData("Cove.G-ui")]  // a segment may only contain letters, digits, and underscores
    [InlineData("CON.Gui")]    // first segment is a Windows reserved device name (CON.Gui is reserved)
    [InlineData("CON")]        // whole name is a reserved device name (single-segment regression)
    [InlineData("class")]      // whole name is a C# keyword (single-segment regression)
    [InlineData("9abc")]       // single segment starting with a digit (single-segment regression)
    [InlineData("my-app")]     // single segment with an invalid char (single-segment regression)
    public void New_InvalidSegmentedName_ReturnsError(string name)
    {
        var result = RunCli("new", name);

        result.ExitCode.Should().Be(1, because: $"'{name}' is not a valid project name. stderr: {result.StdErr}");
        result.StdErr.Should().Contain("Invalid project name");
        Directory.Exists(Path.Combine(_tempDir, name)).Should().BeFalse(
            $"a rejected name must not create the '{name}' directory");
    }

    [Fact]
    public void New_ExistingDirectory_ReturnsError()
    {
        var projectName = "ExistingApp";
        var existingDir = Path.Combine(_tempDir, projectName);
        Directory.CreateDirectory(existingDir);

        var result = RunCli("new", projectName);

        result.ExitCode.Should().Be(1);
        result.StdErr.Should().Contain("already exists");
    }

    [Fact]
    public void New_ProjectReferences_DetectedFromSource()
    {
        // When running from within the Ryn repo, the generated csproj
        // should contain ProjectReference rather than PackageReference.
        // Since tests run from the repo, AppContext.BaseDirectory will
        // resolve up to Ryn.slnx, triggering project references.
        var projectName = "RefTestApp";
        var result = RunCli("new", projectName);

        result.ExitCode.Should().Be(0, because: $"CLI should succeed. stderr: {result.StdErr}");

        var csprojContent = File.ReadAllText(
            Path.Combine(_tempDir, projectName, $"{projectName}.csproj"));

        // When running from within the Ryn repo, FindRynSourceRoot walks up
        // from AppContext.BaseDirectory and finds Ryn.slnx, so we get
        // ProjectReference entries instead of PackageReference to Ryn packages.
        csprojContent.Should().Contain("ProjectReference");
        csprojContent.Should().Contain("Ryn.Core.csproj");
        csprojContent.Should().Contain("Ryn.Callbacks.csproj");
        csprojContent.Should().Contain("Ryn.Ipc.csproj");
        csprojContent.Should().Contain("Ryn.Ipc.Generator.csproj");
        csprojContent.Should().Contain(
            "Ryn.Callbacks.Generator.csproj\" OutputItemType=\"Analyzer\" ReferenceOutputAssembly=\"false\"",
            "the callback generator must be a compile-time analyzer rather than a runtime assembly");
    }

    [Fact]
    public void New_ValidNames_AreAccepted()
    {
        // Verify various valid project names work
        var validNames = new[] { "App", "MyApp", "App123", "my_app", "A" };
        foreach (var name in validNames)
        {
            var result = RunCli("new", name);
            result.ExitCode.Should().Be(0, because: $"'{name}' is a valid project name. stderr: {result.StdErr}");

            // Verify the directory was created
            Directory.Exists(Path.Combine(_tempDir, name)).Should().BeTrue(
                $"directory for '{name}' should exist");
        }
    }

    [Fact]
    public void New_NoArgs_ReturnsError()
    {
        var result = RunCli("new");

        result.ExitCode.Should().Be(1);
        result.StdErr.Should().Contain("Usage:");
    }

    [Fact]
    public void New_CreatesWwwrootDirectory()
    {
        var projectName = "WwwApp";
        var result = RunCli("new", projectName);

        result.ExitCode.Should().Be(0, because: $"CLI should succeed. stderr: {result.StdErr}");

        Directory.Exists(Path.Combine(_tempDir, projectName, "wwwroot"))
            .Should().BeTrue("wwwroot directory should be created");
    }

    [Fact]
    public void New_OutputContainsSuccessMessage()
    {
        var projectName = "OutputApp";
        var result = RunCli("new", projectName);

        result.ExitCode.Should().Be(0, because: $"CLI should succeed. stderr: {result.StdErr}");
        result.StdOut.Should().Contain("created successfully");
        result.StdOut.Should().Contain(projectName);
    }

    [Fact]
    public void New_RynJsonContainsCapabilities()
    {
        var projectName = "CapApp";
        var result = RunCli("new", projectName);

        result.ExitCode.Should().Be(0, because: $"CLI should succeed. stderr: {result.StdErr}");

        var rynJson = File.ReadAllText(Path.Combine(_tempDir, projectName, "ryn.json"));

        // The scaffold now grants only the demo "app" capability so a first-run project
        // can invoke its own commands without being silently denied. The old plugin grants
        // (fs/clipboard/notification) were removed because the template ships no such commands.
        rynJson.Should().Contain("capabilities");
        rynJson.Should().Contain("app");
        rynJson.Should().NotContain("fs");
        rynJson.Should().NotContain("clipboard");
        rynJson.Should().NotContain("notification");
    }

    [Fact]
    public void New_ScaffoldedRynJson_AllowsDemoCommandsButDeniesUnprefixed()
    {
        // Regression for the first-run demo: a freshly scaffolded ryn.json must grant the
        // demo commands (app.greet/app.add/app.getTime) so they work out of the box, while a
        // bare, unprefixed command id is still denied. We resolve the capabilities through the
        // same rules RynCapabilitiesLoader applies (plugin-prefixed grants, no-prefix => denied),
        // exercised against the real scaffold output. The loader itself cannot be called directly
        // here: Ryn.Cli.Tests has no reference to Ryn.Ipc (these tests drive the CLI out-of-process),
        // and Load() reads ryn.json from AppContext.BaseDirectory rather than an arbitrary path.
        var projectName = "DemoCapApp";
        var result = RunCli("new", projectName);

        result.ExitCode.Should().Be(0, because: $"CLI should succeed. stderr: {result.StdErr}");

        var rynJson = File.ReadAllText(Path.Combine(_tempDir, projectName, "ryn.json"));
        var caps = Capabilities.FromRynJson(rynJson);

        // The first-run demo command is allowed because the scaffold grants the "app" plugin.
        caps.IsAllowed("app.greet").Should().BeTrue("the scaffold grants the demo 'app' capability");
        caps.IsAllowed("app.add").Should().BeTrue("the scaffold grants the demo 'app' capability");
        caps.IsAllowed("app.getTime").Should().BeTrue("the scaffold grants the demo 'app' capability");

        // A bare command id with no plugin prefix is denied (mirrors ThrowIfDenied's "no plugin prefix").
        caps.IsAllowed("greet").Should().BeFalse("an unprefixed command has no granting plugin and is denied");
    }

    // ── framework templates (CMP-13) ─────────────────────────────────────────

    /// <summary>
    /// `ryn new --template react|vue|svelte` scaffolds a <c>frontend/</c> Vite project for the named
    /// framework with the same C# backend as the plain scaffold (only Program.cs switches to the
    /// dev-server variant). The builds and IPC behavior are verified by the acceptance harness;
    /// these pin the generated file set per framework.
    /// </summary>
    [Theory]
    [InlineData("react", "main.tsx", "App.tsx", null)]
    [InlineData("vue", "main.ts", "App.vue", "scripts/vue-tsc.cjs")]
    [InlineData("svelte", "main.ts", "App.svelte", "svelte.config.js")]
    public void New_FrameworkTemplate_CreatesFrameworkFrontend(string template, string entry, string component, string? extraFile)
    {
        var projectName = "FrameworkApp";
        var result = RunCli("new", projectName, "--template", template);

        result.ExitCode.Should().Be(0, because: $"--template {template} should scaffold. stderr: {result.StdErr}");

        var projectDir = Path.Combine(_tempDir, projectName);
        var frontendDir = Path.Combine(projectDir, "frontend");

        // The framework's package.json carries the framework-specific dependency set.
        var packageJson = File.ReadAllText(Path.Combine(frontendDir, "package.json"));
        var frameworkDepMarker = template switch
        {
            "react" => "\"react\": \"^",
            "vue" => "\"vue\": \"^",
            _ => "\"svelte\": \"^",
        };
        packageJson.Should().Contain(frameworkDepMarker);
        packageJson.Should().Contain("\"dev\": \"vite\"", because: "ryn dev auto-detects the vite dev script");

        // The Vite config builds into ../wwwroot so production runs serve the built assets.
        File.ReadAllText(Path.Combine(frontendDir, "vite.config.ts"))
            .Should().Contain("outDir: '../wwwroot'");

        File.Exists(Path.Combine(frontendDir, "index.html")).Should().BeTrue();
        File.ReadAllText(Path.Combine(frontendDir, "index.html"))
            .Should().Contain($"/src/{entry}", because: "the framework's entry module is loaded from index.html");

        File.Exists(Path.Combine(frontendDir, "src", entry)).Should().BeTrue($"src/{entry} should exist");
        File.Exists(Path.Combine(frontendDir, "src", component)).Should().BeTrue($"src/{component} should exist");
        if (extraFile is not null)
            File.Exists(Path.Combine(frontendDir, extraFile)).Should().BeTrue($"{extraFile} should exist");

        // Typed window.__ryn declarations ship with every template.
        var dts = File.ReadAllText(Path.Combine(frontendDir, "src", "ryn.d.ts"));
        dts.Should().Contain("invoke(command: string");
        dts.Should().Contain("on(event: string");
        dts.Should().Contain("off(event: string");
        dts.Should().Contain("__ryn: RynBridge");

        // The backend reuses the dev-server-aware Program.cs, and wwwroot stays empty until the
        // frontend build runs (it is build output for Vite-family scaffolds).
        File.ReadAllText(Path.Combine(projectDir, "Program.cs"))
            .Should().Contain("--vite", because: "ryn dev launches the app with --vite in dev mode");
        File.Exists(Path.Combine(projectDir, "wwwroot", "index.html")).Should().BeFalse(
            "wwwroot/index.html is produced by the frontend build, not the scaffold");
    }

    [Fact]
    public void New_UnknownTemplateName_ReturnsErrorWithoutScaffolding()
    {
        var result = RunCli("new", "AngularApp", "--template", "angular");

        result.ExitCode.Should().Be(1, because: "an unknown template name must be rejected");
        result.StdErr.Should().Contain("Unknown template 'angular'");
        result.StdErr.Should().Contain("plain, vite, react, vue, svelte",
            because: "the error must name the valid templates so it is actionable");
        Directory.Exists(Path.Combine(_tempDir, "AngularApp")).Should().BeFalse(
            "a rejected template must not create the project directory");
    }

    [Fact]
    public void New_TemplateEqualsForm_IsAccepted()
    {
        var result = RunCli("new", "EqFormApp", "--template=vue");

        result.ExitCode.Should().Be(0, because: $"--template=vite style assignment should parse. stderr: {result.StdErr}");
        File.Exists(Path.Combine(_tempDir, "EqFormApp", "frontend", "src", "App.vue")).Should().BeTrue();
    }

    [Fact]
    public void New_TemplateFlagWithoutValue_IsRejected()
    {
        var result = RunCli("new", "NoValApp", "--template");

        result.ExitCode.Should().NotBe(0, because: "--template needs a value");
        result.StdErr.Should().Contain("requires a value");
        Directory.Exists(Path.Combine(_tempDir, "NoValApp")).Should().BeFalse();
    }

    [Fact]
    public void New_UnknownOption_IsRejected()
    {
        var result = RunCli("new", "FlagApp", "--bogus");

        result.ExitCode.Should().NotBe(0, because: "unknown flags must be rejected rather than silently ignored");
        result.StdErr.Should().Contain("Unknown option '--bogus'");
    }

    /// <summary>
    /// `--vite` stays the legacy alias for `--template vite`: the vanilla TypeScript scaffold, not a
    /// framework one, and no interactive picker.
    /// </summary>
    [Fact]
    public void New_ViteFlag_StillSelectsVanillaVite()
    {
        var result = RunCli("new", "LegacyViteApp", "--vite");

        result.ExitCode.Should().Be(0, because: $"--vite must keep working. stderr: {result.StdErr}");

        var frontendDir = Path.Combine(_tempDir, "LegacyViteApp", "frontend");
        File.Exists(Path.Combine(frontendDir, "src", "main.ts")).Should().BeTrue();
        File.Exists(Path.Combine(frontendDir, "src", "ryn.d.ts")).Should().BeTrue();

        var packageJson = File.ReadAllText(Path.Combine(frontendDir, "package.json"));
        packageJson.Should().NotContain("react");
        packageJson.Should().NotContain("\"vue\":");
        packageJson.Should().NotContain("svelte");
    }

    /// <summary>
    /// Non-TTY default behavior is pinned: with redirected stdin (how this test runner invokes the
    /// CLI, and how scripts/CI invoke it), `ryn new <name>` without a template flag must produce the
    /// historical plain HTML scaffold and never prompt.
    /// </summary>
    [Fact]
    public void New_NonInteractiveDefault_StaysPlainHtml()
    {
        var result = RunCli("new", "DefaultApp");

        result.ExitCode.Should().Be(0, because: $"the non-interactive default must still succeed. stderr: {result.StdErr}");

        var projectDir = Path.Combine(_tempDir, "DefaultApp");
        File.Exists(Path.Combine(projectDir, "wwwroot", "index.html")).Should().BeTrue(
            "the plain scaffold serves a static wwwroot/index.html");
        Directory.Exists(Path.Combine(projectDir, "frontend")).Should().BeFalse(
            "the non-interactive default must not scaffold a frontend/ directory");
    }

    /// <summary>
    /// Minimal capability evaluator that mirrors the contract enforced by
    /// <c>Ryn.Ipc.RynCapabilitiesLoader</c>/<c>RynCapabilities.ThrowIfDenied</c>: a command is
    /// <c>plugin.command</c>; a plugin granted <c>true</c> allows all of its commands; a command
    /// without a plugin prefix is denied. Reimplemented here (rather than referenced) because this
    /// test project does not link against Ryn.Ipc; see the note in the test above.
    /// </summary>
    private sealed class Capabilities
    {
        private readonly HashSet<string> _allowAllPlugins;

        private Capabilities(HashSet<string> allowAllPlugins) => _allowAllPlugins = allowAllPlugins;

        public static Capabilities FromRynJson(string json)
        {
            var allowAll = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var doc = System.Text.Json.JsonDocument.Parse(json);

            if (doc.RootElement.TryGetProperty("capabilities", out var caps)
                && caps.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                foreach (var plugin in caps.EnumerateObject())
                {
                    if (plugin.Value.ValueKind == System.Text.Json.JsonValueKind.True)
                        allowAll.Add(plugin.Name);
                }
            }

            return new Capabilities(allowAll);
        }

        public bool IsAllowed(string command)
        {
            var dot = command.IndexOf('.', StringComparison.Ordinal);
            if (dot < 0)
                return false; // no plugin prefix => denied, same as ThrowIfDenied

            var prefix = command[..dot];
            return _allowAllPlugins.Contains(prefix);
        }
    }

    private CliResult RunCli(params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"run --project \"{CliProjectPath}\" -- {string.Join(' ', args)}",
            WorkingDirectory = _tempDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // Redirect (and immediately close) stdin so the CLI sees a non-TTY with EOF: the
            // interactive template picker must never trigger under test/script invocation.
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var process = Process.Start(psi)!;
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit(TimeSpan.FromSeconds(120));

        return new CliResult(process.ExitCode, stdout, stderr);
    }

    private static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir, "Ryn.slnx")))
                return dir;
            dir = Path.GetDirectoryName(dir);
        }

        // Fallback: walk up from the test source file
        dir = Path.GetDirectoryName(typeof(NewCommandTests).Assembly.Location);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir, "Ryn.slnx")))
                return dir;
            dir = Path.GetDirectoryName(dir);
        }

        throw new InvalidOperationException("Could not find Ryn repository root (Ryn.slnx)");
    }

    private sealed record CliResult(int ExitCode, string StdOut, string StdErr);
}
