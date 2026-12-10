using FluentAssertions;
using Ryn.Cli.Commands;
using Xunit;

namespace Ryn.Cli.Tests;

/// <summary>
/// <c>ryn bundle --help</c> documents the version precedence as: the <c>--version</c> flag, then
/// <c>bundle.version</c> from ryn.json, then 1.0.0. Each platform bundler reads that metadata itself, so every
/// one is driven directly with a fake publish directory (no <c>dotnet publish</c>) and its version-bearing
/// artifact is checked.
/// </summary>
public sealed class BundleVersionTests : IDisposable
{
    private const string ProjectName = "App";

    private readonly string _projectDir;
    private readonly string _publishDir;

    public BundleVersionTests()
    {
        _projectDir = Path.Combine(Path.GetTempPath(), $"ryn-bundle-version-{Guid.NewGuid():N}");
        _publishDir = Path.Combine(_projectDir, "publish");
        Directory.CreateDirectory(_publishDir);
        File.WriteAllText(Path.Combine(_publishDir, ProjectName + ".dll"), "");
        // A ready-made .icns keeps the macOS bundler from shelling out to sips/iconutil.
        File.WriteAllText(Path.Combine(_projectDir, "icon.icns"), "");
        File.WriteAllText(Path.Combine(_projectDir, "ryn.json"), """{ "bundle": { "version": "1.2.3" } }""");
    }

    public void Dispose() => Directory.Delete(_projectDir, recursive: true);

    // The Linux AppDir bundler shells out to chmod, which a Windows host does not have.
    public static TheoryData<string> Platforms()
    {
        var platforms = new TheoryData<string> { "macos", "windows" };
        if (!OperatingSystem.IsWindows())
            platforms.Add("linux");
        return platforms;
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public void VersionFlag_OverridesRynJsonVersion(string platform)
    {
        var artifact = Bundle(platform, ["--version", "9.8.7", "--icon", "icon.icns"]);

        artifact.Should().Contain("9.8.7").And.NotContain("1.2.3");
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public void RynJsonVersion_IsUsed_WithoutVersionFlag(string platform)
    {
        var artifact = Bundle(platform, ["--icon", "icon.icns"]);

        artifact.Should().Contain("1.2.3");
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public void Version_DefaultsTo100_WithoutFlagOrRynJson(string platform)
    {
        File.Delete(Path.Combine(_projectDir, "ryn.json"));

        var artifact = Bundle(platform, ["--icon", "icon.icns"]);

        artifact.Should().Contain("1.0.0");
    }

    /// <summary>Runs one platform's bundler and returns the text of the artifact that carries the version.</summary>
    private string Bundle(string platform, string[] args)
    {
        var bundleRoot = Path.Combine(_projectDir, "bin", "bundle");
        var (exitCode, artifact) = platform switch
        {
            "macos" => (BundleCommand.CreateMacAppBundle(_projectDir, ProjectName, _publishDir, args),
                Path.Combine(bundleRoot, ProjectName + ".app", "Contents", "Info.plist")),
            "windows" => (BundleCommand.CreateWindowsBundle(_projectDir, ProjectName, _publishDir, args, embedContent: false),
                Path.Combine(bundleRoot, ProjectName, ProjectName + ".wxs")),
            "linux" => (BundleCommand.CreateLinuxBundle(_projectDir, ProjectName, _publishDir, args, embedContent: false),
                Path.Combine(bundleRoot, "build-appimage.sh")),
            _ => throw new ArgumentOutOfRangeException(nameof(platform), platform, null),
        };

        exitCode.Should().Be(0);
        return File.ReadAllText(artifact);
    }
}
