using FluentAssertions;
using Xunit;

namespace Ryn.Ipc.Tests;

#pragma warning disable CA1515 // xunit only discovers public collection definitions
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CurrentDirectoryIsolation
{
    public const string Name = "Process current directory";
}
#pragma warning restore CA1515

/// <summary>
/// Relative <c>ryn.json</c> scope entries are documented as relative to the app directory. They must stay
/// anchored to <see cref="AppContext.BaseDirectory"/> whatever the process's current directory is, since a
/// desktop app's CWD depends on how it was launched. Each test moves the CWD to a fresh temp directory so a
/// CWD-relative resolution is observable; the collection is non-parallel because the CWD is process-wide.
/// </summary>
[Collection(CurrentDirectoryIsolation.Name)]
public sealed class CapabilityScopeBaseDirectoryTests : IDisposable
{
    private readonly string _originalCwd = Directory.GetCurrentDirectory();
    private readonly string _tempCwd;
    private readonly string _cwd;

    public CapabilityScopeBaseDirectoryTests()
    {
        _tempCwd = Path.Combine(Path.GetTempPath(), $"ryn-cwd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_tempCwd, "data"));
        Directory.SetCurrentDirectory(_tempCwd);
        // What a CWD-relative resolution would produce (on macOS the temp dir is reported via /private).
        _cwd = Directory.GetCurrentDirectory();
    }

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_originalCwd);
        Directory.Delete(_tempCwd, recursive: true);
    }

    private static string InApp(string relative) =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, relative));

    [Theory]
    [InlineData("data", "data")]
    [InlineData("./data", "data")]
    [InlineData("data/logs", "data/logs")]
    [InlineData("$APP_DATA/data", "data")]
    public void RelativeScope_IsAnchoredToAppDirectory_NotCurrentDirectory(string entry, string expected)
    {
        var resolved = RynCapabilitiesLoader.ResolveScopePath(entry);

        resolved.Should().Be(InApp(expected));
        resolved.Should().NotStartWith(_cwd);
    }

    [Fact]
    public void ParsedScope_RelativeEntries_AreAnchoredToAppDirectory()
    {
        var caps = RynCapabilitiesLoader.Parse("""
        {
          "capabilities": {
            "fs": { "allow": ["readTextFile"], "scope": ["data", "data/**", "/abs/path"] }
          }
        }
        """);

        caps.GetScope("fs")!.AllowedPaths.Should().Equal(
            InApp("data"),
            Path.Combine(AppContext.BaseDirectory, "data/**").Replace('\\', '/'),
            // On Windows "/abs/path" is drive-relative: it takes the app directory's drive, never the working directory's.
            Path.GetFullPath("/abs/path", AppContext.BaseDirectory));
    }

    [Fact]
    public void GlobAndLiteralScopes_ShareTheAppDirectoryBase()
    {
        var literal = RynCapabilitiesLoader.ResolveScopePath("data").Replace('\\', '/');
        var glob = RynCapabilitiesLoader.ResolveScopePath("data/**");

        glob.Should().Be(literal + "/**");
    }

    // ".." is resolved against the app directory like any other relative segment, so it can never be used to
    // reach relative to the launch directory.
    [Theory]
    [InlineData("../outside", "../outside")]
    [InlineData("data/../../outside", "../outside")]
    [InlineData("$APP_DATA/../Resources", "../Resources")]
    public void DotDotScope_IsResolvedAgainstAppDirectory_NotCurrentDirectory(string entry, string expected)
    {
        var resolved = RynCapabilitiesLoader.ResolveScopePath(entry);

        resolved.Should().Be(InApp(expected));
        resolved.Should().NotStartWith(Path.GetDirectoryName(_cwd)!);
    }

    // $APP_DATA is the only scope variable: "~" and "$HOME" are not expanded. Such an entry is an ordinary
    // relative path, so it too stays inside the app directory instead of following the CWD.
    [Theory]
    [InlineData("~/docs")]
    [InlineData("$HOME/docs")]
    public void HomeTokens_AreNotExpanded_AndStayAnchoredToAppDirectory(string entry)
    {
        var resolved = RynCapabilitiesLoader.ResolveScopePath(entry);

        resolved.Should().Be(InApp(entry));
        resolved.Should().NotStartWith(_cwd);
    }

    [Fact]
    public void EmptyScopeEntry_IsRejected_RatherThanGrantingTheAppDirectory()
    {
        var act = () => RynCapabilitiesLoader.ResolveScopePath("");

        act.Should().Throw<InvalidOperationException>();
    }
}
