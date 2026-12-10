using System.Diagnostics;
using FluentAssertions;
using Ryn.Core;
using Ryn.Plugins.Autostart;
using Xunit;

namespace Ryn.Plugins.Tests;

/// <summary>Backends write into a per-test temporary home; nothing touches the real LaunchAgents or
/// ~/.config/autostart.</summary>
public sealed class AutostartBackendTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "ryn-autostart-tests", Guid.NewGuid().ToString("N"));
    private static readonly string[] Args = ["--hidden", "flag value", "100%", "say \"hi\" & <bye>", "$HOME\\x", "'q'", "ünï"];
    private static readonly string[] DesktopFileValidators = ["/usr/bin/desktop-file-validate", "/usr/local/bin/desktop-file-validate"];

    public AutostartBackendTests() => Directory.CreateDirectory(_home);

    public void Dispose() => Directory.Delete(_home, recursive: true);

    private static (int ExitCode, string Output) Run(string fileName, params string[] arguments)
    {
        var psi = new ProcessStartInfo(fileName) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
            psi.ArgumentList.Add(argument);
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit(15_000).Should().BeTrue($"{fileName} must not hang");
        return (process.ExitCode, stdout.Result + stderr.Result);
    }

    [Fact]
    public void LaunchAgent_EnableWritesALintCleanPlistAndDisableRemovesIt()
    {
        if (!OperatingSystem.IsMacOS()) return;

        var backend = new LaunchAgentAutostartBackend(_home);
        var plist = Path.Combine(_home, "Library", "LaunchAgents", "com.example.app.plist");
        backend.IsEnabled("com.example.app").Should().BeFalse();
        backend.Disable("com.example.app"); // LaunchAgents does not exist yet: still a no-op

        backend.Enable("com.example.app", "/Applications/My App.app/Contents/MacOS/My App", Args, "My App");
        backend.IsEnabled("com.example.app").Should().BeTrue();
        File.GetUnixFileMode(plist).Should().Be(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
            "launchd ignores agents that are group- or world-writable");

        var (lintExit, lintOutput) = Run("plutil", "-lint", plist);
        lintExit.Should().Be(0, lintOutput);

        // plutil reads back exactly the label, the program and every argument.
        var (jsonExit, json) = Run("plutil", "-convert", "json", "-o", "-", plist);
        jsonExit.Should().Be(0, json);
        using var document = System.Text.Json.JsonDocument.Parse(json);
        document.RootElement.GetProperty("Label").GetString().Should().Be("com.example.app");
        document.RootElement.GetProperty("RunAtLoad").GetBoolean().Should().BeTrue();
        document.RootElement.GetProperty("ProgramArguments").EnumerateArray().Select(e => e.GetString())
            .Should().Equal(["/Applications/My App.app/Contents/MacOS/My App", .. Args]);

        backend.Disable("com.example.app");
        File.Exists(plist).Should().BeFalse();
        backend.IsEnabled("com.example.app").Should().BeFalse();
    }

    [Fact]
    public void LaunchAgent_EnableIsIdempotentAndLeavesNoTemporaryFiles()
    {
        if (!OperatingSystem.IsMacOS()) return;

        var backend = new LaunchAgentAutostartBackend(_home);
        backend.Enable("com.example.app", "/bin/a", ["--one"], "A");
        backend.Enable("com.example.app", "/bin/a", ["--two"], "A");

        var agents = Path.Combine(_home, "Library", "LaunchAgents");
        Directory.GetFiles(agents).Should().ContainSingle().Which.Should().EndWith("com.example.app.plist");
        File.ReadAllText(Path.Combine(agents, "com.example.app.plist")).Should().Contain("--two").And.NotContain("--one");
    }

    [Fact]
    public void LaunchAgent_RejectsCharactersAPlistCannotHold()
    {
        if (!OperatingSystem.IsMacOS()) return;

        ArgumentException? rejected = null;
        try
        {
            LaunchAgentAutostartBackend.BuildPlist("com.example.app", "/bin/a", ["bell\a"]);
        }
        catch (ArgumentException ex)
        {
            rejected = ex;
        }

        rejected.Should().NotBeNull();
    }

    [Fact]
    public void Xdg_EnableWritesTheDesktopEntryAndDisableRemovesIt()
    {
        if (!OperatingSystem.IsLinux()) return;

        var backend = new XdgAutostartBackend(_home);
        var entry = Path.Combine(_home, "autostart", "com.example.app.desktop");
        backend.Disable("com.example.app"); // autostart does not exist yet: still a no-op

        backend.Enable("com.example.app", "/opt/my app/myapp", ["--hidden", "flag value"], "My App");
        backend.IsEnabled("com.example.app").Should().BeTrue();
        File.ReadAllText(entry).Should().Be(
            "[Desktop Entry]\nType=Application\nName=My App\nExec=\"/opt/my app/myapp\" --hidden \"flag value\"\n" +
            "Terminal=false\nX-GNOME-Autostart-enabled=true\n");

        backend.Disable("com.example.app");
        File.Exists(entry).Should().BeFalse();
    }

    [Fact]
    public void Xdg_DesktopEntryPassesDesktopFileValidateWhenInstalled()
    {
        if (!OperatingSystem.IsLinux()) return;
        var validator = DesktopFileValidators.FirstOrDefault(File.Exists);
        if (validator is null) return;

        var backend = new XdgAutostartBackend(_home);
        backend.Enable("com.example.app", "/opt/my app/myapp", Args, "My App");
        var (exitCode, output) = Run(validator, Path.Combine(_home, "autostart", "com.example.app.desktop"));
        exitCode.Should().Be(0, output);
    }

    [Fact]
    public void Xdg_ConfigHomeFollowsTheBaseDirectorySpec()
    {
        if (!OperatingSystem.IsLinux()) return;

        XdgAutostartBackend.ResolveConfigHome("/custom/config", "/home/u").Should().Be("/custom/config");
        XdgAutostartBackend.ResolveConfigHome(null, "/home/u").Should().Be(Path.Combine("/home/u", ".config"));
        XdgAutostartBackend.ResolveConfigHome("", "/home/u").Should().Be(Path.Combine("/home/u", ".config"));
        XdgAutostartBackend.ResolveConfigHome("relative/dir", "/home/u").Should().Be(
            Path.Combine("/home/u", ".config"), "relative XDG paths are invalid and ignored");
    }

    [Fact]
    public void DesktopExec_QuotesAndEscapesPerTheDesktopEntrySpec()
    {
        AutostartPaths.BuildDesktopExec("/usr/bin/app", ["--flag"]).Should().Be("/usr/bin/app --flag");
        AutostartPaths.BuildDesktopExec("/opt/my app/app", [""]).Should().Be("\"/opt/my app/app\" \"\"");
        // Field codes: a literal percent is doubled.
        AutostartPaths.BuildDesktopExec("/a", ["100%"]).Should().Be("/a 100%%");
        // Inside quotes `"`, `$`, backtick and backslash get a backslash, then the string escape doubles every
        // backslash: the spec's "\\$" for a dollar and four backslashes for one backslash.
        AutostartPaths.BuildDesktopExec("/a", ["$HOME"]).Should().Be("/a \"\\\\$HOME\"");
        AutostartPaths.BuildDesktopExec("/a", ["a\\b"]).Should().Be("/a \"a\\\\\\\\b\"");
        AutostartPaths.BuildDesktopExec("/a", ["say \"hi\""]).Should().Be("/a \"say \\\\\"hi\\\\\"\"");
        AutostartPaths.BuildDesktopExec("/a", ["two\nlines"]).Should().Be("/a \"two\\nlines\"");
    }

    [Fact]
    public void RunKeyValue_QuotesPerCommandLineToArgvW()
    {
        AutostartPaths.QuoteWindowsArg(@"C:\plain\app.exe").Should().Be(@"C:\plain\app.exe");
        AutostartPaths.QuoteWindowsArg(@"C:\my app\app.exe").Should().Be(@"""C:\my app\app.exe""");
        AutostartPaths.QuoteWindowsArg("").Should().Be("\"\"");
        AutostartPaths.QuoteWindowsArg("say \"hi\"").Should().Be("\"say \\\"hi\\\"\"");
        AutostartPaths.QuoteWindowsArg(@"trailing\").Should().Be(@"trailing\");
        AutostartPaths.QuoteWindowsArg(@"dir with space\").Should().Be("\"dir with space\\\\\"");

        AutostartPaths.BuildRunKeyValue(@"C:\Program Files\MyApp\app.exe", ["--flag", "a b"])
            .Should().Be(@"""C:\Program Files\MyApp\app.exe"" --flag ""a b""");
    }

    [Fact]
    public void ResolveExecutablePath_RefusesPathsThatWouldNotWorkAtTheNextLogin()
    {
        AutostartPaths.ResolveExecutablePath("/Applications/Foo.app/Contents/MacOS/Foo")
            .Should().Be("/Applications/Foo.app/Contents/MacOS/Foo");

        var host = () => AutostartPaths.ResolveExecutablePath("/usr/local/share/dotnet/dotnet");
        host.Should().Throw<InvalidOperationException>().WithMessage("*dotnet*");
        var translocated = () => AutostartPaths.ResolveExecutablePath(
            "/private/var/folders/x/AppTranslocation/1234/d/Foo.app/Contents/MacOS/Foo");
        translocated.Should().Throw<InvalidOperationException>().WithMessage("*Translocation*");
    }

    [Theory]
    [InlineData("com.example.app")]
    [InlineData("MyApp_2-beta")]
    public void ValidateEntryName_AcceptsReverseDnsNames(string name) =>
        FluentActions.Invoking(() => AutostartPaths.ValidateEntryName(name)).Should().NotThrow();

    [Theory]
    [InlineData("")]
    [InlineData("com.example/sub")]
    [InlineData("com\\example")]
    [InlineData("..")]
    [InlineData(".hidden")]
    [InlineData("has space")]
    [InlineData("new\nline")]
    public void ValidateEntryName_RejectsAnythingElse(string name) =>
        FluentActions.Invoking(() => AutostartPaths.ValidateEntryName(name)).Should().Throw<ArgumentException>();
}

public sealed class AutostartServiceTests
{
    private sealed class FakeBackend : IAutostartBackend
    {
        public List<(string EntryName, string ExecutablePath, IReadOnlyList<string> Args, string DisplayName)> Enables { get; } = [];
        public List<string> Disables { get; } = [];
        public bool Exists { get; set; }

        public void Enable(string entryName, string executablePath, IReadOnlyList<string> args, string displayName)
            => Enables.Add((entryName, executablePath, args, displayName));

        public void Disable(string entryName) => Disables.Add(entryName);

        public bool IsEnabled(string entryName) => Exists;
    }

    private static AutostartService CreateService(
        FakeBackend backend,
        Action<AutostartOptions>? configure = null,
        RynOptions? appOptions = null,
        string entryAssembly = "EntryApp")
    {
        var options = new AutostartOptions();
        configure?.Invoke(options);
        return new AutostartService(
            backend,
            options,
            appOptions ?? new RynOptions { ApplicationId = "com.example.service", Title = "Service App" },
            entryAssembly,
            static () => "/opt/app/app");
    }

    [Fact]
    public void EntryName_DefaultsToTheApplicationIdTheAppSet()
    {
        var backend = new FakeBackend();
        var service = CreateService(backend);
        service.EntryName.Should().Be("com.example.service");

        service.Enable(["--x"]);
        var enable = backend.Enables.Should().ContainSingle().Subject;
        enable.EntryName.Should().Be("com.example.service");
        enable.ExecutablePath.Should().Be("/opt/app/app");
        enable.Args.Should().Equal("--x");
        enable.DisplayName.Should().Be("Service App");
    }

    [Fact]
    public void EntryName_WithoutAnApplicationIdUsesTheEntryAssemblyNotTheSharedDefault()
    {
        var first = CreateService(new FakeBackend(), appOptions: new RynOptions(), entryAssembly: "FirstApp");
        var second = CreateService(new FakeBackend(), appOptions: new RynOptions(), entryAssembly: "SecondApp");
        first.EntryName.Should().Be("FirstApp");
        second.EntryName.Should().Be("SecondApp");
    }

    [Fact]
    public void EntryName_OverrideIsValidated()
    {
        CreateService(new FakeBackend(), options => options.EntryName = "com.example.override")
            .EntryName.Should().Be("com.example.override");
        var invalid = () => CreateService(new FakeBackend(), options => options.EntryName = "../escape");
        invalid.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Enable_WithoutArgumentsUsesTheConfiguredOnes()
    {
        var backend = new FakeBackend();
        var service = CreateService(backend, options => options.Args.Add("--minimized"));

        service.Enable();
        backend.Enables.Should().ContainSingle().Which.Args.Should().Equal("--minimized");
    }

    [Fact]
    public void Commands_MapToTheService()
    {
        var backend = new FakeBackend();
        var commands = new AutostartCommands(CreateService(backend, options => options.Args.Add("--default")));

        commands.Enable();
        backend.Enables.Should().ContainSingle().Which.Args.Should().Equal("--default");

        commands.IsEnabled().Should().BeFalse();
        backend.Exists = true;
        commands.IsEnabled().Should().BeTrue();

        commands.Disable();
        backend.Disables.Should().ContainSingle().Which.Should().Be("com.example.service");
    }
}
