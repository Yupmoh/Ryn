using System.Net;
using FluentAssertions;
using Ryn.Ipc;
using Ryn.Plugins.Http;
using Xunit;

namespace Ryn.Plugins.Tests;

/// <summary>
/// http plugin scope/SSRF unit cover: URL scope glob matching on the normalized URL, the private
/// network guard's IP-level ranges, the deny-by-default scheme+scope validation, and the
/// ryn.json urlScope merge (fs.scope pattern: declared scopes act as an extra ceiling, empty = deny-all).
/// </summary>
public sealed class HttpScopeTests
{
    #region UrlScopeMatcher

    [Theory]
    [InlineData("https://api.example.com/**", "https://api.example.com/v1/users?x=1", true)]
    [InlineData("https://api.example.com/**", "https://api.example.com/", true)]
    [InlineData("https://api.example.com/**", "https://api.example.com", true)]
    [InlineData("https://api.example.com/v1", "https://api.example.com/v1/x", false)]
    [InlineData("https://api.example.com/*", "https://api.example.com/v1/x", false)]
    [InlineData("https://api.example.com/*", "https://api.example.com/users", true)]
    [InlineData("https://*.example.com/**", "https://api.example.com/x", true)]
    [InlineData("https://*.example.com/**", "https://evil.com/x", false)]
    [InlineData("https://*.example.com/**", "https://api.example.com.evil.com/x", false)]
    [InlineData("https://api.example.com/**", "http://api.example.com/x", false)]
    [InlineData("http://localhost:8099/**", "http://localhost:8099/A", true)]
    [InlineData("http://localhost/**", "http://localhost:8099/A", false)]
    [InlineData("https://**", "https://anything.org/deep/path", true)]
    public void UrlScopeMatcher_MatchesNormalizedUrls(string scope, string url, bool expected)
    {
        UrlScopeMatcher.IsAllowed([scope], new Uri(url)).Should().Be(expected);
    }

    [Theory]
    [InlineData("https://api.example.com/**", "https://api.example.com:443/x", true)]   // default port stripped
    [InlineData("https://api.example.com/**", "https://api.example.com:8443/x", false)] // non-default port needs its own scope
    [InlineData("https://api.example.com:8443/**", "https://api.example.com:8443/x", true)]
    [InlineData("HTTPS://API.EXAMPLE.COM/**", "https://api.example.com/x", true)]       // case-insensitive
    public void UrlScopeMatcher_HandlesPortsAndCase(string scope, string url, bool expected)
    {
        UrlScopeMatcher.IsAllowed([scope], new Uri(url)).Should().Be(expected);
    }

    #endregion

    #region PrivateNetworkGuard

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.255", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.1.1", true)]
    [InlineData("169.254.1.2", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("224.0.0.1", true)]
    [InlineData("240.0.0.1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("1.1.1.1", false)]
    public void PrivateNetworkGuard_ClassifiesIPv4(string address, bool expectedPrivate)
    {
        PrivateNetworkGuard.IsPrivate(IPAddress.Parse(address)).Should().Be(expectedPrivate);
    }

    [Theory]
    [InlineData("::1", true)]
    [InlineData("::", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fc00::1", true)]
    [InlineData("fd12:3456::1", true)]
    [InlineData("ff02::1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("::ffff:8.8.8.8", false)]
    [InlineData("2606:4700::1111", false)]
    public void PrivateNetworkGuard_ClassifiesIPv6(string address, bool expectedPrivate)
    {
        PrivateNetworkGuard.IsPrivate(IPAddress.Parse(address)).Should().Be(expectedPrivate);
    }

    [Fact]
    public void PrivateNetworkGuard_AnyPrivateBlocksMixedAnswers()
    {
        PrivateNetworkGuard.AnyPrivate([IPAddress.Parse("8.8.8.8"), IPAddress.Parse("10.0.0.1")]).Should().BeTrue();
        PrivateNetworkGuard.AnyPrivate([IPAddress.Parse("8.8.8.8"), IPAddress.Parse("1.1.1.1")]).Should().BeFalse();
    }

    #endregion

    #region ValidateUrl (scheme + scopes)

    private static HttpFetchService NewService(Action<HttpOptions>? configure = null)
    {
        var options = new HttpOptions();
        configure?.Invoke(options);
        return new HttpFetchService(options);
    }

    [Fact]
    public void NoScopes_DeniesEverything()
    {
        using var service = NewService();
        var act = () => service.ValidateUrl("https://api.example.com/x");
        act.Should().Throw<UnauthorizedAccessException>().WithMessage("*deny-by-default*");
    }

    [Fact]
    public void HttpScheme_IsDeniedByDefault_AndAllowedWhenConfigured()
    {
        using var service = NewService(o => o.AllowedScopes.Add("http://localhost:8099/**"));
        var act = () => service.ValidateUrl("http://localhost:8099/A");
        act.Should().Throw<UnauthorizedAccessException>().WithMessage("*AllowedSchemes*");

        using var permissive = NewService(o =>
        {
            o.AllowedSchemes.Add("http");
            o.AllowedScopes.Add("http://localhost:8099/**");
        });
        permissive.ValidateUrl("http://localhost:8099/A").Should().NotBeNull();
    }

    [Fact]
    public void NonHttpsScheme_IsRejected()
    {
        using var service = NewService(o => o.AllowedScopes.Add("ftp://example.com/**"));
        var act = () => service.ValidateUrl("ftp://example.com/file");
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void OutOfScopeUrl_IsRejected()
    {
        using var service = NewService(o => o.AllowedScopes.Add("https://api.example.com/**"));
        var act = () => service.ValidateUrl("https://evil.example.com/steal");
        act.Should().Throw<UnauthorizedAccessException>().WithMessage("*not within any configured URL scope*");
    }

    [Fact]
    public void InScopeUrl_IsAccepted()
    {
        using var service = NewService(o => o.AllowedScopes.Add("https://api.example.com/**"));
        service.ValidateUrl("https://api.example.com/v1/x").Should().NotBeNull();
    }

    [Fact]
    public void RelativeUrl_IsRejected()
    {
        using var service = NewService(o => o.AllowedScopes.Add("https://**"));
        var act = () => service.ValidateUrl("/just/a/path");
        act.Should().Throw<ArgumentException>();
    }

    #endregion

    #region ryn.json urlScope merge

    [Fact]
    public void Merge_WithEmptyUrlScope_IsExplicitDenyAll()
    {
        var options = new HttpOptions { AllowedScopes = { "https://**" } };
        HttpCapabilityScopeMerger.MergeUrlScopes(options, new CapabilityScope(null, null, allowedUrls: []));

        options.AccessDenied.Should().BeTrue();
        options.AllowedScopes.Should().BeEmpty();
        using var service = new HttpFetchService(options);
        var act = () => service.ValidateUrl("https://api.example.com/x");
        act.Should().Throw<UnauthorizedAccessException>().WithMessage("*deny-all*");
    }

    [Fact]
    public void Merge_WithDeclaredUrlScopes_AddsCeiling()
    {
        var options = new HttpOptions { AllowedScopes = { "https://api.example.com/**" } };
        HttpCapabilityScopeMerger.MergeUrlScopes(options, new CapabilityScope(
            null, null, allowedUrls: ["https://api.example.com/v1/**"]));

        using var service = new HttpFetchService(options);
        service.ValidateUrl("https://api.example.com/v1/users").Should().NotBeNull();
        var act = () => service.ValidateUrl("https://api.example.com/v2/users");
        act.Should().Throw<UnauthorizedAccessException>().WithMessage("*urlScope*");
    }

    [Fact]
    public void Merge_WithoutUrlPolicy_LeavesProgrammaticScopesAsIs()
    {
        var options = new HttpOptions();
        HttpCapabilityScopeMerger.MergeUrlScopes(options, new CapabilityScope(["$APP_DATA/**"], null));

        options.AccessDenied.Should().BeFalse();
        options.CapabilityScopes.Should().BeEmpty();
    }

    [Fact]
    public void CapabilityScope_ExposesUrlPolicy()
    {
        new CapabilityScope(null, null).HasUrlPolicy.Should().BeFalse();
        new CapabilityScope(null, null, allowedUrls: []).HasUrlPolicy.Should().BeTrue();
    }

    #endregion
}
