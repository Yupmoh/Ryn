using System.Diagnostics;
using System.IO.Compression;

namespace Ryn.Cli.Commands;

internal static class BuildCommand
{
    internal static int Execute(ReadOnlySpan<string> args)
    {
        var (csproj, error) = ProjectResolver.Resolve(
            Directory.GetCurrentDirectory(), ProjectResolver.ReadExplicitProject(args));
        if (csproj is null)
        {
            Console.Error.WriteLine(error);
            return 1;
        }

        var projectDir = Path.GetDirectoryName(csproj)!;
        var projectName = Path.GetFileNameWithoutExtension(csproj);
        var useAot = args.Contains("--aot");
        var embedContent = args.Contains("--embed");
        var zipPath = Path.Combine(projectDir, "ryn_embedded_content.zip");

        if (embedContent)
        {
            var wwwroot = Path.Combine(projectDir, "wwwroot");
            if (Directory.Exists(wwwroot))
            {
                if (File.Exists(zipPath)) File.Delete(zipPath);
                ZipFile.CreateFromDirectory(wwwroot, zipPath);
                Console.WriteLine("  Embedded wwwroot content into zip");
            }
            else
            {
                Console.Error.WriteLine("  --embed specified but no wwwroot/ directory found.");
                return 1;
            }
        }

        var dotnet = DotnetResolver.ResolveOrReport();
        if (dotnet is null)
            return 1;

        Console.WriteLine($"Building {projectName} for release...");

        var arguments = "publish -c Release --nologo";
        if (useAot)
        {
            arguments += " -p:PublishAot=true";
            Console.WriteLine("  NativeAOT enabled");
        }
        if (embedContent)
            arguments += " -p:RynEmbedContent=true";

        var psi = new ProcessStartInfo
        {
            FileName = dotnet,
            Arguments = arguments,
            WorkingDirectory = projectDir,
            UseShellExecute = false,
        };
        NativeAotToolchain.Configure(psi, useAot);
        var process = Process.Start(psi);

        process?.WaitForExit();
        var succeeded = process?.ExitCode == 0;

        // Resolve the real publish output through MSBuild so a net11.0 (or RID-published) app is not
        // misreported as bin/Release/net10.0 (CMP-07). The query re-runs publish with the same
        // arguments, so it must run while the staged zip still exists: without it, that re-run would
        // rebuild the app without its embedded content (BundleCommand orders it the same way).
        var outputDir = succeeded ? MsBuildQuery.ResolvePublishDir(dotnet, projectDir, arguments) : null;

        // The staged zip is a transient build input: once publish has run it is baked into the
        // assembly as a manifest resource (via Ryn.Core.targets), so remove it from the project dir
        // so it does not linger or get committed. Run regardless of build outcome.
        if (embedContent && File.Exists(zipPath))
        {
            try { File.Delete(zipPath); }
            catch (IOException) { /* best-effort cleanup; a leftover zip is harmless */ }
            catch (UnauthorizedAccessException) { /* best-effort cleanup */ }
        }

        if (succeeded)
        {
            Console.WriteLine();
            Console.WriteLine(outputDir is null ? "  Build succeeded." : $"  Build succeeded: {outputDir}");
        }
        else
        {
            Console.Error.WriteLine("  Build failed.");
        }

        return process?.ExitCode ?? 1;
    }
}
