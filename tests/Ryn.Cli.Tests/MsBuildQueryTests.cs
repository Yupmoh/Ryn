using FluentAssertions;
using Xunit;

namespace Ryn.Cli.Tests;

/// <summary>
/// Output-directory resolution shared by `ryn dev`, `ryn build` and `ryn bundle` (CMP-07). The
/// end-to-end cases evaluate real throwaway projects outside the repo, so no repo-wide
/// Directory.Build.props shapes the paths MSBuild reports, exactly as for an app made by `ryn new`.
/// </summary>
public sealed class MsBuildQueryTests : IDisposable
{
    private readonly DirectoryInfo _projectDir = Directory.CreateTempSubdirectory("ryn-msbuild-query-");

    public void Dispose() => _projectDir.Delete(recursive: true);

    [Fact]
    public void NormalizeSeparators_ConvertsWindowsSeparatorsOffWindows()
    {
        var normalized = MsBuildQuery.NormalizeSeparators(@"bin\Debug/net11.0/");

        normalized.Should().Be(OperatingSystem.IsWindows() ? @"bin\Debug/net11.0/" : "bin/Debug/net11.0/");
    }

    [Theory]
    [InlineData("net10.0;net11.0", "net10.0")]
    [InlineData(" ; net11.0 ;", "net11.0")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void FirstFramework_PicksTheFirstListedFramework(string? targetFrameworks, string? expected)
    {
        MsBuildQuery.FirstFramework(targetFrameworks).Should().Be(expected);
    }

    [Fact]
    public void ParsePropertiesJson_ReadsThePropertiesObjectAfterAnyPreamble()
    {
        var properties = MsBuildQuery.ParsePropertiesJson(
            """
            Welcome to .NET!
            {
              "Properties": {
                "OutputPath": "bin\\Debug/",
                "TargetFramework": "",
                "TargetFrameworks": "net10.0;net11.0"
              }
            }
            """);

        properties.Should().NotBeNull();
        properties!["OutputPath"].Should().Be(@"bin\Debug/");
        properties["TargetFramework"].Should().BeEmpty();
        properties["TargetFrameworks"].Should().Be("net10.0;net11.0");
    }

    [Theory]
    [InlineData("")]
    [InlineData("bin/Debug/net10.0/")]
    [InlineData("{ not json")]
    [InlineData("""{ "Items": {} }""")]
    public void ParsePropertiesJson_UnexpectedOutput_ReturnsNull(string stdout)
    {
        MsBuildQuery.ParsePropertiesJson(stdout).Should().BeNull();
    }

    [Fact]
    public void ResolveDevBuildTarget_Net11App_ResolvesItsRealOutputDirectory()
    {
        // MSBuild reports this app's OutputPath as bin\Debug/net11.0/ on macOS and Linux. Used as-is,
        // the backslash became part of a file name and ryn dev fell back to bin/Debug/net10.0.
        WriteProject("<TargetFramework>net11.0</TargetFramework>");

        var target = MsBuildQuery.ResolveDevBuildTarget(Dotnet(), _projectDir.FullName);

        target.Framework.Should().BeNull("a single-target project builds without -f");
        target.OutputDir.Should().Be(Path.Combine(_projectDir.FullName, "bin", "Debug", "net11.0"));
    }

    [Fact]
    public void ResolveDevBuildTarget_MultiTargetedApp_SelectsTheFirstFrameworkAndItsOutput()
    {
        // The outer evaluation of a multi-targeted project has no TargetFramework, so its OutputPath is
        // bin/Debug/ with no framework folder: launching from there finds no executable.
        WriteProject("<TargetFrameworks>net11.0;net10.0</TargetFrameworks>");

        var target = MsBuildQuery.ResolveDevBuildTarget(Dotnet(), _projectDir.FullName);

        target.Framework.Should().Be("net11.0");
        target.OutputDir.Should().Be(Path.Combine(_projectDir.FullName, "bin", "Debug", "net11.0"));
    }

    [Fact]
    public void ResolvePublishDir_Net11AppWithoutRid_ResolvesItsRealPublishDirectory()
    {
        // `ryn build` publishes without a RID, and MSBuild reports bin\Release/net11.0/publish/ for that.
        // A publish query runs the (incremental) publish, so the project needs an entry point.
        WriteProject("<TargetFramework>net11.0</TargetFramework>");
        File.WriteAllText(Path.Combine(_projectDir.FullName, "Program.cs"), "System.Console.WriteLine();");

        var resolved = MsBuildQuery.ResolvePublishDir(Dotnet(), _projectDir.FullName, "publish -c Release --nologo");

        resolved.Should().NotBeNull();
        Path.TrimEndingDirectorySeparator(resolved!)
            .Should().Be(Path.Combine(_projectDir.FullName, "bin", "Release", "net11.0", "publish"));
    }

    private void WriteProject(string frameworkProperty) =>
        File.WriteAllText(
            Path.Combine(_projectDir.FullName, "App.csproj"),
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                {frameworkProperty}
              </PropertyGroup>
            </Project>
            """);

    private static string Dotnet() =>
        DotnetResolver.Resolve() ?? throw new InvalidOperationException("dotnet is required for the MSBuild evaluation tests");
}
