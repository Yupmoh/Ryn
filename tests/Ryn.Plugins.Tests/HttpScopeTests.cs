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

    // Encoded separators: Uri keeps %2F/%5C verbatim, but servers and reverse proxies that decode them
    // before normalizing route these to /admin, so a path-prefix scope must not be escapable that way.
    [Theory]
    [InlineData("https://api.example.com/v1/**", "https://api.example.com/v1/a%2F..%2F..%2Fadmin", false)]
    [InlineData("https://api.example.com/v1/**", "https://api.example.com/v1/a%2f..%2f..%2fadmin", false)]
    [InlineData("https://api.example.com/v1/**", "https://api.example.com/v1/a%5C..%5C..%5Cadmin", false)]
    [InlineData("https://api.example.com/v1/**", "https://api.example.com/v1/%2e%2e/admin", false)]
    [InlineData("https://api.example.com/v1/**", "https://api.example.com/v1\\..\\admin", false)]
    [InlineData("https://api.example.com/v1/*", "https://api.example.com/v1/a%2Fb", false)]
    [InlineData("https://api.example.com/v1/**", "https://api.example.com/v1/a%2F..%2Fb", true)]
    [InlineData("https://gitlab.com/api/v4/**", "https://gitlab.com/api/v4/projects/group%2Fproject", true)]
    public void UrlScopeMatcher_JudgesTheDecodedEffectivePath(string scope, string url, bool expected)
    {
        UrlScopeMatcher.IsAllowed([scope], new Uri(url)).Should().Be(expected);
    }

    // The query never changes which host or resource is contacted, so it is not part of the match.
    [Theory]
    [InlineData("https://api.example.com/v1/*", "https://api.example.com/v1/users?next=/home", true)]
    [InlineData("https://api.example.com/v1/users", "https://api.example.com/v1/users?page=2", true)]
    [InlineData("https://api.example.com/v1/users", "https://api.example.com/v1/users/x?page=2", false)]
    public void UrlScopeMatcher_IgnoresTheQueryString(string scope, string url, bool expected)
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

    // IPv6 forms that embed an IPv4 destination are judged by it; NAT64 answers for public IPv4 hosts
    // (what IPv6-only networks synthesize for e.g. api.github.com) stay reachable.
    [Theory]
    [InlineData("64:ff9b::7f00:1", true)]      // NAT64 -> 127.0.0.1
    [InlineData("64:ff9b::a00:1", true)]       // NAT64 -> 10.0.0.1
    [InlineData("64:ff9b::808:808", false)]    // NAT64 -> 8.8.8.8
    [InlineData("64:ff9b:1::1", true)]         // local-use NAT64 prefix
    [InlineData("2002:7f00:1::1", true)]       // 6to4 -> 127.0.0.1
    [InlineData("2002:c0a8:101::1", true)]     // 6to4 -> 192.168.1.1
    [InlineData("2002:808:808::1", false)]     // 6to4 -> 8.8.8.8
    [InlineData("::127.0.0.1", true)]          // deprecated IPv4-compatible
    [InlineData("::8.8.8.8", true)]            // IPv4-compatible: fail closed
    [InlineData("::ffff:0:7f00:1", true)]      // IPv4-translated
    [InlineData("2001:0:4136:e378::1", true)]  // Teredo
    [InlineData("100::1", true)]               // discard-only
    [InlineData("fec0::1", true)]              // site-local
    public void PrivateNetworkGuard_JudgesEmbeddedIPv4Forms(string address, bool expectedPrivate)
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

    [Theory]
    [InlineData("https://api.example.com@evil.example/steal")]   // userinfo that looks like the allowed host
    [InlineData("https://user:secret@api.example.com/x")]        // credentials for an allowed host
    public void UrlsWithEmbeddedCredentials_AreRejected(string url)
    {
        using var service = NewService(o => o.AllowedScopes.Add("https://**"));
        var act = () => service.ValidateUrl(url);
        act.Should().Throw<ArgumentException>().WithMessage("*credentials*");
    }

    [Theory]
    [InlineData("http://2130706433/x")]
    [InlineData("http://0x7f000001/x")]
    [InlineData("http://017700000001/x")]
    [InlineData("http://127.1/x")]
    public void NumericIpLiteralForms_AreCanonicalizedBeforeScopeMatching(string url)
    {
        // Alternate IPv4 spellings are canonicalized before matching, so they are judged as 127.0.0.1
        // (and the SSRF guard sees the same address; see HttpFetchTests).
        using var service = NewService(o =>
        {
            o.AllowedSchemes.Add("http");
            o.AllowedScopes.Add("http://127.0.0.1/**");
        });
        service.ValidateUrl(url).IdnHost.Should().Be("127.0.0.1");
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
    public void Merge_WithOnlyDeclaredUrlScopes_UsesThemAsTheScopes()
    {
        // ryn.json alone configures the plugin (the documented setup): no programmatic scopes needed.
        var options = new HttpOptions();
        HttpCapabilityScopeMerger.MergeUrlScopes(options, new CapabilityScope(
            null, null, allowedUrls: ["https://api.example.com/v1/**"]));

        options.AccessDenied.Should().BeFalse();
        using var service = new HttpFetchService(options);
        service.ValidateUrl("https://api.example.com/v1/users").Should().NotBeNull();
        var act = () => service.ValidateUrl("https://api.example.com/v2/users");
        act.Should().Throw<UnauthorizedAccessException>();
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
