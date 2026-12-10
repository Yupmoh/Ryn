using FluentAssertions;
using Ryn.Plugins.FileSystem;
using Ryn.Plugins.Shell;
using Xunit;

namespace Ryn.Plugins.Tests;

#pragma warning disable CA1515 // xunit only discovers public collection definitions
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CurrentDirectoryIsolation
{
    public const string Name = "Process current directory";
}
#pragma warning restore CA1515

/// <summary>
/// Relative scope entries consumed by the fs and shell plugins are anchored to the app base directory
/// (<see cref="AppContext.BaseDirectory"/>), never to the process's current directory, which depends on how
/// the app was launched. Each test moves the CWD to a temp directory holding a planted copy of the scope, so
/// a CWD-relative resolution is observable; the collection is non-parallel because the CWD is process-wide.
/// Request paths are page-supplied, so the traversal tests also prove they cannot leave the anchored scope.
/// </summary>
[Collection(CurrentDirectoryIsolation.Name)]
public sealed class ScopeBaseDirectoryTests : IDisposable
{
    private readonly string _originalCwd = Directory.GetCurrentDirectory();
    private readonly string _scope = $"ryn-scope-{Guid.NewGuid():N}";
    private readonly string _tempCwd;
    private readonly string _cwd;
    private readonly string _appScope;

    public ScopeBaseDirectoryTests()
    {
        _tempCwd = Path.Combine(Path.GetTempPath(), $"ryn-cwd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_tempCwd, _scope));
        File.WriteAllText(Path.Combine(_tempCwd, _scope, "secret.txt"), "planted in the launch directory");

        _appScope = Path.Combine(AppContext.BaseDirectory, _scope);
        Directory.CreateDirectory(_appScope);
        File.WriteAllText(Path.Combine(_appScope, "notes.txt"), "app data");

        Directory.SetCurrentDirectory(_tempCwd);
        // What a CWD-relative resolution would produce (on macOS the temp dir is reported via /private).
        _cwd = Directory.GetCurrentDirectory();
    }

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_originalCwd);
        Directory.Delete(_tempCwd, recursive: true);
        Directory.Delete(_appScope, recursive: true);
    }

    private PathValidator RelativeScopeValidator() =>
        new(new FileSystemOptions { AllowedPaths = [_scope] });

    [Fact]
    public void RelativeAllowedPath_DoesNotGrantTheCurrentDirectory()
    {
        var act = () => RelativeScopeValidator().Resolve(Path.Combine(_cwd, _scope, "secret.txt"));

        act.Should().Throw<UnauthorizedAccessException>();
    }

    [Fact]
    public void RelativeAllowedPath_IsAnchoredToAppDirectory()
    {
        var validator = RelativeScopeValidator();
        var expected = PathValidator.Canonicalize(Path.Combine(_appScope, "notes.txt"));

        validator.Resolve($"{_scope}/notes.txt").Should().Be(expected);
        validator.Resolve(Path.Combine(_appScope, "notes.txt")).Should().Be(expected);
    }

    [Theory]
    [InlineData("{scope}/../outside.txt")]
    [InlineData("{scope}/../../outside.txt")]
    [InlineData("{scope}/sub/../../outside.txt")]
    [InlineData("{scope}/./../{scope}-evil/x.txt")]
    [InlineData("{app}/{scope}/../outside.txt")]
    [InlineData("{cwd}/{scope}/../{scope}/secret.txt")]
    public void TraversalRequest_CannotLeaveAnchoredScope(string template)
    {
        var request = template
            .Replace("{scope}", _scope, StringComparison.Ordinal)
            .Replace("{app}", AppContext.BaseDirectory.TrimEnd('/', '\\'), StringComparison.Ordinal)
            .Replace("{cwd}", _cwd, StringComparison.Ordinal);

        var act = () => RelativeScopeValidator().Resolve(request);

        act.Should().Throw<UnauthorizedAccessException>();
    }

    // Separators that are only "encoded" — percent-escapes, which are never decoded, and on Unix a backslash,
    // which is a filename character there — must not let a request out of the anchored scope, whether the
    // scope is a plain directory or the glob the loader produces for "<scope>/**".
    [Theory]
    [InlineData("{scope}%2F..%2F..%2Foutside.txt", false)]
    [InlineData("{scope}%2F..%2F..%2Foutside.txt", true)]
    [InlineData("{scope}/..%2F..%2Foutside.txt", false)]
    [InlineData("{scope}/..%2F..%2Foutside.txt", true)]
    [InlineData("{scope}/..%5C..%5Coutside.txt", false)]
    [InlineData("{scope}/..%5C..%5Coutside.txt", true)]
    [InlineData("{scope}\\..\\..\\outside.txt", false)]
    [InlineData("{scope}\\..\\..\\outside.txt", true)]
    [InlineData("{scope}\\planted.txt", false)]
    [InlineData("{scope}\\planted.txt", true)]
    [InlineData("{scope}/sub\\..\\..\\..\\outside.txt", false)]
    [InlineData("{scope}/sub\\..\\..\\..\\outside.txt", true)]
    public void EncodedSeparatorRequest_CannotLeaveAnchoredScope(string template, bool globScope)
    {
        var request = template.Replace("{scope}", _scope, StringComparison.Ordinal);
        var allowed = globScope ? _appScope.Replace('\\', '/') + "/**" : _scope;
        var validator = new PathValidator(new FileSystemOptions { AllowedPaths = [allowed] });

        string resolved;
        try
        {
            resolved = validator.Resolve(request);
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        resolved.Should().StartWith(
            PathValidator.Canonicalize(_appScope) + Path.DirectorySeparatorChar,
            $"'{request}' resolved to '{resolved}', which must stay inside the scope");
    }

    [Fact]
    public void SymlinkInsideAnchoredScope_CannotReachTheCurrentDirectory()
    {
        var link = Path.Combine(_appScope, "link");
        try
        {
            Directory.CreateSymbolicLink(link, Path.Combine(_cwd, _scope));
        }
        catch (UnauthorizedAccessException)
        {
            return; // symlink creation needs a privilege on some Windows hosts
        }

        var act = () => RelativeScopeValidator().Resolve($"{_scope}/link/secret.txt");

        act.Should().Throw<UnauthorizedAccessException>();
    }

    [Fact]
    public void RelativeCommandPath_IsAnchoredToAppDirectory()
    {
        var policy = new ShellExecutionPolicy(new ShellOptions { AllowedCommands = ["bin/tool"] });

        policy.ValidateAndResolveCommand("bin/tool")
            .Should().Be(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "bin", "tool")));

        var fromLaunchDirectory = () => policy.ValidateAndResolveCommand(Path.Combine(_cwd, "bin", "tool"));
        fromLaunchDirectory.Should().Throw<UnauthorizedAccessException>();
    }

    [Fact]
    public void BareCommand_IsNotResolvedThroughRelativePathEntry()
    {
        var name = $"ryn-planted-{Guid.NewGuid():N}";
        var planted = Path.Combine(_cwd, "relbin", name + (OperatingSystem.IsWindows() ? ".exe" : ""));
        Directory.CreateDirectory(Path.GetDirectoryName(planted)!);
        File.WriteAllBytes(planted, [0]);

        var originalPath = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", "relbin" + Path.PathSeparator + originalPath);
        try
        {
            var policy = new ShellExecutionPolicy(new ShellOptions { AllowedCommands = [name] });

            var act = () => policy.ValidateAndResolveCommand(name);

            act.Should().Throw<UnauthorizedAccessException>();
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", originalPath);
        }
    }
}
