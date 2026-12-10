using FluentAssertions;
using Ryn.Core.Internal;
using Xunit;

namespace Ryn.Core.Tests;

/// <summary>
/// A URL a page supplies through <c>window.open</c> must never create IPC trust: unless the app already trusts its
/// origin, the window gets neither the bridge (an implicitly trusted URL origin) nor an IPC-only server. A URL from
/// C# keeps its implicit trust. Exercises the projection a secondary window is created from and the two decisions
/// <see cref="RynWindow"/> takes from it, without a native webview.
/// </summary>
public sealed class PageOpenedUrlTrustTests
{
    private static RynOptions Project(string url, bool openedByPage, Func<string, bool> appTrustsOrigin) =>
        NativeAppHost.ProjectWindowOptions(
            new RynWindowOptions { Url = new Uri(url), OpenedByPage = openedByPage }, appTrustsOrigin);

    [Theory]
    [InlineData("http://127.0.0.1:5555/")]
    [InlineData("http://localhost:5555/panel")]
    [InlineData("https://example.com/")]
    public void PageSuppliedUrl_WithUntrustedOrigin_GetsNoIpcTrust(string target)
    {
        var options = Project(target, openedByPage: true, _ => false);

        RynWindow.ImplicitUrlIpcOrigin(options).Should().BeNull();
        RynWindow.StartsIpcOnlyServer(options).Should().BeFalse();
    }

    [Fact]
    public void PageSuppliedUrl_IsCheckedByOrigin()
    {
        string? asked = null;

        Project("http://127.0.0.1:5555/deep/path?q=1", openedByPage: true, origin =>
        {
            asked = origin;
            return false;
        });

        asked.Should().Be("http://127.0.0.1:5555");
    }

    [Fact]
    public void PageSuppliedUrl_WithOriginTheAppAlreadyTrusts_KeepsTrust()
    {
        var options = Project("http://localhost:5173/settings", openedByPage: true,
            origin => origin == "http://localhost:5173");

        RynWindow.ImplicitUrlIpcOrigin(options).Should().Be("http://localhost:5173");
        RynWindow.StartsIpcOnlyServer(options).Should().BeTrue();
    }

    [Fact]
    public void CSharpUrl_KeepsImplicitTrust()
    {
        var options = Project("http://127.0.0.1:5555/", openedByPage: false, _ => false);

        RynWindow.ImplicitUrlIpcOrigin(options).Should().Be("http://127.0.0.1:5555");
        RynWindow.StartsIpcOnlyServer(options).Should().BeTrue();
    }

    [Fact]
    public void CSharpAllowedOrigins_StillGrantTrustExplicitly()
    {
        var windowOptions = new RynWindowOptions { Url = new Uri("https://example.com/") };
        windowOptions.AllowedOrigins.Add("https://example.com");

        var options = NativeAppHost.ProjectWindowOptions(windowOptions, _ => false);

        options.AllowedOrigins.Should().Equal("https://example.com");
    }
}
