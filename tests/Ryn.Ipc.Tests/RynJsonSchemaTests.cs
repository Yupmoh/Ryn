using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using FluentAssertions;
using Json.Schema;
using Xunit;

namespace Ryn.Ipc.Tests;

/// <summary>
/// Validates the JSON Schema published for <c>ryn.json</c> against every manifest in the
/// repository. The schema lives in <c>website/schema/ryn.schema.json</c> (it is deployed with
/// the documentation site and referenced by the <c>$schema</c> key apps can put into their
/// manifest). Keeping this in the test suite means a capability-file feature that is added
/// without updating the schema fails CI before it can ship stale editor autocompletion.
/// </summary>
public sealed class RynJsonSchemaTests
{
    // JsonSchema.Net registers the schema document by its $id in a process-wide registry on
    // first load; loading it per test would try to register the same document again. One
    // shared instance is fine: evaluation is read-only.
    private static readonly JsonSchema Schema = JsonSchema.FromFile(SchemaPath());

    [Fact]
    public void SchemaFile_ExistsAndParses()
    {
        Schema.Should().NotBeNull();
    }

    public static IEnumerable<object[]> RepoManifests()
    {
        var root = RepoRoot();
        foreach (var path in Directory.EnumerateFiles(Path.Combine(root, "samples"), "ryn.json", SearchOption.AllDirectories))
            yield return [path];
        yield return [Path.Combine(root, "templates", "ryn-app", "ryn.json")];
    }

    [Theory]
    [MemberData(nameof(RepoManifests))]
    public void RepoManifests_ValidateAgainstPublishedSchema(string path)
    {
        var node = JsonElement.Parse(File.ReadAllText(path));

        var results = Schema.Evaluate(node, new EvaluationOptions { OutputFormat = OutputFormat.List });

        results.IsValid.Should().BeTrue(
            "every ryn.json shipped in the repo must conform to the published schema (website/schema/ryn.schema.json). {0}",
            Describe(results));
    }

    [Fact]
    public void Schema_AcceptsSchemaKeyAndRejectsTopLevelTypos()
    {
        Schema.Evaluate(JsonElement.Parse(
            """
            { "$schema": "https://yupmoh.github.io/Ryn/schema/ryn.schema.json", "capabilities": { "app": true } }
            """)).IsValid.Should().BeTrue();
        // A misspelled top-level key is the classic silent misconfiguration (the loader would
        // then run with no capabilities section and fail closed in release), so the schema must
        // reject it instead of letting the typo pass validation.
        Schema.Evaluate(JsonElement.Parse(
            """
            { "capability": { "app": true } }
            """)).IsValid.Should().BeFalse();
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
