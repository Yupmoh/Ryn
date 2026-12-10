using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using FluentAssertions;
using Ryn.Cli.Commands;
using Xunit;

namespace Ryn.Cli.Tests;

/// <summary>
/// `ryn build` runs in-process against a throwaway project outside the repo whose embed wiring mirrors
/// Ryn.Core.targets (the staged zip becomes a manifest resource only while it exists).
/// </summary>
public sealed class BuildCommandTests : IDisposable
{
    private readonly DirectoryInfo _projectDir = Directory.CreateTempSubdirectory("ryn-build-command-");

    public void Dispose() => _projectDir.Delete(recursive: true);

    [Fact]
    public void Embed_PublishedAssemblyKeepsTheEmbeddedContent()
    {
        // Resolving the publish directory re-runs publish with the same arguments. Run after the staged
        // zip was deleted, that second publish rebuilt the app without the resource, so the reported
        // output shipped no content at all.
        File.WriteAllText(Path.Combine(_projectDir.FullName, "App.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup Condition="'$(RynEmbedContent)' == 'true' AND Exists('ryn_embedded_content.zip')">
                <EmbeddedResource Include="ryn_embedded_content.zip" LogicalName="ryn_embedded_content.zip" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(_projectDir.FullName, "Program.cs"), "System.Console.WriteLine();");
        Directory.CreateDirectory(Path.Combine(_projectDir.FullName, "wwwroot"));
        File.WriteAllText(Path.Combine(_projectDir.FullName, "wwwroot", "index.html"), "<p>hi</p>");

        BuildCommand.Execute(["--project", _projectDir.FullName, "--embed"]).Should().Be(0);

        var published = Path.Combine(_projectDir.FullName, "bin", "Release", "net10.0", "publish", "App.dll");
        ManifestResourceNames(published).Should().Contain("ryn_embedded_content.zip");
        File.Exists(Path.Combine(_projectDir.FullName, "ryn_embedded_content.zip"))
            .Should().BeFalse("the staged zip is still cleaned up");
    }

    private static List<string> ManifestResourceNames(string assemblyPath)
    {
        using var stream = File.OpenRead(assemblyPath);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        return metadata.ManifestResources
            .Select(handle => metadata.GetString(metadata.GetManifestResource(handle).Name))
            .ToList();
    }
}
