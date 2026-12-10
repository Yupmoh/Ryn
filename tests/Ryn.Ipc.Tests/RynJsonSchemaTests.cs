using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Json.Schema;
using Xunit;

namespace Ryn.Ipc.Tests;

/// <summary>
/// Validates the JSON Schema published for <c>ryn.json</c> (<c>website/schema/ryn.schema.json</c>,
/// deployed with the documentation site and referenced by the <c>$schema</c> key of every scaffolded
/// app). An editor flags anything this schema rejects, so it must accept every key and shape Ryn
/// honors: a key the runtime reads but the schema lacks would show a false error in every app that
/// uses it.
/// </summary>
public sealed class RynJsonSchemaTests
{
    // JsonSchema.Net registers the schema document by its $id in a process-wide registry on
    // first load; loading it per test would try to register the same document again. One
    // shared instance is fine: evaluation is read-only.
    private static readonly JsonSchema Schema = JsonSchema.FromFile(SchemaPath());

    // The hand-written manifests only: build output (bin/, obj/) carries copies of them, which would
    // make the case list depend on what happens to be built.
    public static IEnumerable<object[]> RepoManifests()
    {
        var root = RepoRoot();
        var samples = Path.Combine(root, "samples");
        foreach (var path in Directory.EnumerateFiles(samples, "ryn.json", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var segments = Path.GetRelativePath(samples, path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!segments.Any(segment => segment is "bin" or "obj" or "node_modules"))
                yield return [path];
        }
        yield return [Path.Combine(root, "templates", "ryn-app", "ryn.json")];
    }

    [Theory]
    [MemberData(nameof(RepoManifests))]
    public void RepoManifests_ValidateAgainstPublishedSchema(string path)
    {
        var results = Evaluate(File.ReadAllText(path));

        results.IsValid.Should().BeTrue(
            "every ryn.json shipped in the repo must conform to the published schema (website/schema/ryn.schema.json). {0}",
            Describe(results));
    }

    [Fact]
    public void Schema_AcceptsEveryShapeRynHonors()
    {
        const string manifest = """
            {
              "$schema": "https://yupmoh.github.io/Ryn/schema/ryn.schema.json",
              "capabilities": {
                "app": true,
                "audio": false,
                "fs": { "allow": ["readTextFile"], "deny": ["remove"], "scope": ["$APP_DATA/**", "/var/data"] },
                "dialog": { "deny": ["save"] },
                "shell": {
                  "allow": ["execute", "open"],
                  "commands": ["git"],
                  "scopedCommands": [
                    { "name": "git", "args": ["status", { "validator": "^[\\w./-]+$" }] },
                    { "name": "my-terminal-program", "args": [] },
                    { "name": "legacy-any-args" }
                  ],
                  "open": { "schemes": ["https", "mailto"] }
                },
                "terminal": { "allow": ["create", "attach"] },
                "http": { "allow": ["fetch"], "urlScope": ["https://api.example.com/**"] },
                "store": true
              },
              "bundle": {
                "identifier": "com.example.myapp",
                "version": "1.2.3",
                "icon": "assets/icon.png",
                "sign": "Developer ID Application: Example",
                "manufacturer": "Example Inc.",
                "categories": "Development;",
                "comment": "An example app",
                "deepLinkSchemes": ["myapp"]
              },
              "dev": { "command": "npm run dev", "url": "http://localhost:5173" }
            }
            """;

        var results = Evaluate(manifest);
        results.IsValid.Should().BeTrue(Describe(results));

        // The same document must be one the runtime actually honors, not just one the schema likes.
        var caps = RynCapabilitiesLoader.Parse(manifest);
        caps.GetScope("fs")!.AllowedPaths.Should().HaveCount(2);
        caps.GetScope("shell")!.CommandScopes.Should().HaveCount(3);
        caps.GetScope("shell")!.AllowedSchemes.Should().Equal("https", "mailto");
        caps.GetScope("http")!.AllowedUrls.Should().Equal("https://api.example.com/**");
        var denied = () => caps.ThrowIfDenied("dialog.save");
        denied.Should().Throw<RynCommandDeniedException>();
    }

    [Fact]
    public void Schema_DeclaresEveryKeyRynReads()
    {
        // Ryn reads ryn.json with JsonElement.TryGetProperty: RynCapabilitiesLoader for the capabilities
        // object, `ryn bundle` for the bundle object and `ryn dev` for the dev object. Every key they read
        // must be declared in the schema, otherwise a key added to the code without the schema becomes a
        // false editor error.
        var root = RepoRoot();
        var readKeys = new[]
            {
                Path.Combine(root, "src", "Ryn.Ipc", "RynCapabilitiesLoader.cs"),
                Path.Combine(root, "src", "Ryn.Cli", "Commands", "BundleCommand.cs"),
                Path.Combine(root, "src", "Ryn.Cli", "Commands", "DevSettings.cs"),
            }
            .SelectMany(file => Regex.Matches(File.ReadAllText(file), @"TryGetProperty\(""([^""]+)""").Select(m => m.Groups[1].Value))
            .ToHashSet(StringComparer.Ordinal);
        readKeys.Should().Contain(["capabilities", "scopedCommands", "urlScope", "bundle", "comment", "dev", "url"], "the source scan must find the keys it guards");

        using var schema = JsonDocument.Parse(File.ReadAllText(SchemaPath()));
        var declared = new HashSet<string>(StringComparer.Ordinal);
        CollectDeclaredProperties(schema.RootElement, declared);

        readKeys.Except(declared).Should().BeEmpty("website/schema/ryn.schema.json must declare every key Ryn reads from ryn.json");
    }

    [Fact]
    public void Schema_AcceptsSchemaKeyAndRejectsTopLevelTypos()
    {
        Evaluate("""
            { "$schema": "https://yupmoh.github.io/Ryn/schema/ryn.schema.json", "capabilities": { "app": true } }
            """).IsValid.Should().BeTrue();
        // A misspelled top-level key is the classic silent misconfiguration (the loader would
        // then run with no capabilities section and fail closed in release), so the schema must
        // reject it instead of letting the typo pass validation.
        Evaluate("""
            { "capability": { "app": true } }
            """).IsValid.Should().BeFalse();
    }

    private static EvaluationResults Evaluate(string json) =>
        Schema.Evaluate(JsonElement.Parse(json), new EvaluationOptions { OutputFormat = OutputFormat.List });

    private static void CollectDeclaredProperties(JsonElement element, HashSet<string> declared)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                CollectDeclaredProperties(item, declared);
            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
            return;

        foreach (var property in element.EnumerateObject())
        {
            if (property.NameEquals("properties") && property.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var declaredProperty in property.Value.EnumerateObject())
                    declared.Add(declaredProperty.Name);
            }

            CollectDeclaredProperties(property.Value, declared);
        }
    }

    private static string SchemaPath() => Path.Combine(RepoRoot(), "website", "schema", "ryn.schema.json");

    // Walks up from the test output directory to the repository root so the test is stable
    // across build layouts.
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Ryn.slnx")))
            dir = dir.Parent;

        dir.Should().NotBeNull("Ryn.slnx should be findable above the test output directory");
        return dir!.FullName;
    }

    private static string Describe(EvaluationResults results)
    {
        if (results.IsValid) return string.Empty;
        var parts = new List<string>();
        if (results.Details is not null)
        {
            foreach (var detail in results.Details)
            {
                if (detail.Errors is not null && detail.Errors.Count > 0)
                    parts.Add($"{detail.InstanceLocation}: {string.Join("; ", detail.Errors.Values)}");
            }
        }

        return parts.Count == 0 ? "(no details)" : string.Join(" | ", parts);
    }
}
