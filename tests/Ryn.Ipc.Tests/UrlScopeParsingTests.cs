using FluentAssertions;
using Xunit;

namespace Ryn.Ipc.Tests;

/// <summary>
/// The <c>http.urlScope</c> capability key: parsed verbatim (no path resolution), surfaced through
/// <see cref="CapabilityScope.AllowedUrls"/>/<see cref="CapabilityScope.HasUrlPolicy"/>, and an empty
/// array is a real, non-null deny-all policy.
/// </summary>
public sealed class UrlScopeParsingTests
{
    [Fact]
    public void UrlScope_IsParsedVerbatimIntoAllowedUrls()
    {
        var caps = RynCapabilitiesLoader.Parse("""
            { "capabilities": { "http": {
                "allow": ["fetch"],
                "urlScope": ["https://api.example.com/**", "http://localhost:8099/*"]
            } } }
            """);

        var scope = caps.GetScope("http");
        scope.Should().NotBeNull();
        scope!.HasUrlPolicy.Should().BeTrue();
        scope.AllowedUrls.Should().BeEquivalentTo("https://api.example.com/**", "http://localhost:8099/*");
    }

    [Fact]
    public void EmptyUrlScope_IsAnExplicitDenyAllPolicy()
    {
        var caps = RynCapabilitiesLoader.Parse("""
            { "capabilities": { "http": { "allow": ["fetch"], "urlScope": [] } } }
            """);

        var scope = caps.GetScope("http");
        scope!.HasUrlPolicy.Should().BeTrue();
        scope.AllowedUrls.Should().BeEmpty();
    }

    [Fact]
    public void PluginWithoutUrlScope_HasNoUrlPolicy()
    {
        var caps = RynCapabilitiesLoader.Parse("""
            { "capabilities": { "fs": { "allow": ["readTextFile"], "scope": ["$APP_DATA/**"] } } }
            """);

        caps.GetScope("fs")!.HasUrlPolicy.Should().BeFalse();
        caps.GetScope("fs")!.HasPathPolicy.Should().BeTrue();
    }
}
