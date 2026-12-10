using FluentAssertions;
using Ryn.Core;
using Xunit;

namespace Ryn.Core.Tests;

public sealed class WebViewPermissionOriginTests
{
    [Theory]
    [InlineData("http://localhost:8765/a.html?x=1#y", "http://localhost:8765/")]
    [InlineData("https://example.com/", "https://example.com/")]
    [InlineData("ryn://app/index.html", "ryn://app/")]
    public void PermissionOrigin_KeepsSchemeHostAndPort(string page, string expected) =>
        RynWebView.PermissionOrigin(page).Should().Be(new Uri(expected));

    // A page without a host-based origin used to throw inside the native permission callback, which surfaced as an
    // unhandled exception and skipped the app's permission callback entirely.
    [Theory]
    [InlineData("about:blank")]
    [InlineData("data:text/html,<p>hi</p>")]
    [InlineData("blob:http://localhost:8765/0b1f")]
    [InlineData("not a url")]
    public void PermissionOrigin_IsNullWithoutHostBasedOrigin(string page) =>
        RynWebView.PermissionOrigin(page).Should().BeNull();
}
