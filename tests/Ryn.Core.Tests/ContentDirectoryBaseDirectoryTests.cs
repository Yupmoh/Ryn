using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Ryn.Core.Internal;
using Xunit;

namespace Ryn.Core.Tests;

#pragma warning disable CA1515 // xunit only discovers public collection definitions
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CurrentDirectoryIsolation
{
    public const string Name = "Process current directory";
}
#pragma warning restore CA1515

/// <summary>
/// Whatever is served from the content directory is the app's trusted page, with the IPC bridge, so a relative
/// <c>ContentDirectory</c> must be anchored to the app directory (<see cref="AppContext.BaseDirectory"/>), never
/// the launch-dependent current directory. Every window, main or secondary, hands its content directory to one of
/// two sinks: the local web server or the <c>ryn://</c> scheme handler. Each test moves the CWD to a temp directory
/// holding a planted copy of the content; the collection is non-parallel because the CWD is process-wide.
/// </summary>
[Collection(CurrentDirectoryIsolation.Name)]
public sealed class ContentDirectoryBaseDirectoryTests : IDisposable
{
    private readonly string _originalCwd = Directory.GetCurrentDirectory();
    private readonly string _content = $"ryn-content-{Guid.NewGuid():N}";
    private readonly string _tempCwd;
    private readonly string _appContent;

    public ContentDirectoryBaseDirectoryTests()
    {
        _tempCwd = Path.Combine(Path.GetTempPath(), $"ryn-cwd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_tempCwd, _content));
        File.WriteAllText(Path.Combine(_tempCwd, _content, "index.html"), "<html>PLANTED</html>");

        _appContent = Path.Combine(AppContext.BaseDirectory, _content);
        Directory.CreateDirectory(_appContent);
        File.WriteAllText(Path.Combine(_appContent, "index.html"), "<html>APP</html>");

        Directory.SetCurrentDirectory(_tempCwd);
    }

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_originalCwd);
        Directory.Delete(_tempCwd, recursive: true);
        Directory.Delete(_appContent, recursive: true);
    }

    [Fact]
    public async Task LocalServer_ServesRelativeContentDirectoryFromAppDirectory()
    {
        await using var server = new LocalWebServer(_content, preferredPort: 29020);
        await server.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(server.Url) };

        var body = await client.GetStringAsync(new Uri("/", UriKind.Relative));

        body.Should().Contain("APP").And.NotContain("PLANTED");
    }

    [Fact]
    public void SchemeHandler_AnchorsRelativeContentDirectoryToAppDirectory()
    {
        // SetContentDirectory only records the resolved root; no native webview is needed to observe it.
        var webView = (RynWebView)RuntimeHelpers.GetUninitializedObject(typeof(RynWebView));

        webView.SetContentDirectory(_content);

        var root = typeof(RynWebView)
            .GetField("_contentDirectory", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(webView);
        root.Should().Be(Path.GetFullPath(_appContent));
    }

    [Fact]
    public void AbsoluteContentDirectory_IsUsedAsIs()
    {
        var webView = (RynWebView)RuntimeHelpers.GetUninitializedObject(typeof(RynWebView));
        var absolute = Path.Combine(_tempCwd, _content);

        webView.SetContentDirectory(absolute);

        typeof(RynWebView)
            .GetField("_contentDirectory", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(webView)
            .Should().Be(Path.GetFullPath(absolute));
    }
}
