using System.Buffers;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Ryn.Core;
using Ryn.Core.Internal;
using Xunit;

namespace Ryn.Ipc.Tests;

/// <summary>
/// A window opened over a content directory serves it as the app's trusted page, with the IPC bridge and the app's
/// capabilities. <c>window.open</c> is reachable from the page, so its <c>contentDirectory</c> must stay inside the
/// app's own content root after canonicalization; otherwise a compromised page could serve <c>/</c> or the home
/// folder as trusted content. Driven through the real dispatcher and generated router.
/// </summary>
public sealed class WindowOpenContentDirectoryTests : IDisposable
{
    private readonly string _temp;
    private readonly string _root;
    private readonly string _outside;

    public WindowOpenContentDirectoryTests()
    {
        _temp = Path.Combine(Path.GetTempPath(), $"ryn-open-{Guid.NewGuid():N}");
        _root = Path.Combine(_temp, "wwwroot");
        _outside = Path.Combine(_temp, "outside");
        Directory.CreateDirectory(Path.Combine(_root, "panel"));
        Directory.CreateDirectory(Path.Combine(_temp, "wwwroot-evil"));
        Directory.CreateDirectory(_outside);
    }

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    [Theory]
    [InlineData("panel")]
    [InlineData("./panel/")]
    [InlineData("panel/../panel")]
    public async Task ContentDirectory_InsideContentRoot_OpensCanonicalDirectory(string requested)
    {
        var (dispatcher, manager) = Build(new RynOptions { ContentDirectory = _root });

        await Open(dispatcher, requested);

        manager.Last.Should().NotBeNull();
        manager.Last!.ContentDirectory.Should().Be(RynPath.Canonicalize(Path.Combine(_root, "panel")));
    }

    [Fact]
    public async Task ContentDirectory_AbsolutePathInsideContentRoot_IsAllowed()
    {
        var (dispatcher, manager) = Build(new RynOptions { ContentDirectory = _root });

        await Open(dispatcher, Path.Combine(_root, "panel"));

        manager.Last!.ContentDirectory.Should().Be(RynPath.Canonicalize(Path.Combine(_root, "panel")));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("{home}")]
    [InlineData("{outside}")]
    [InlineData("..")]
    [InlineData("../outside")]
    [InlineData("panel/../../outside")]
    [InlineData("../wwwroot-evil")]
    public async Task ContentDirectory_OutsideContentRoot_IsRejected(string template)
    {
        ArgumentNullException.ThrowIfNull(template);
        var requested = template
            .Replace("{home}", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.Ordinal)
            .Replace("{outside}", _outside, StringComparison.Ordinal);
        var (dispatcher, manager) = Build(new RynOptions { ContentDirectory = _root });

        var act = () => Open(dispatcher, requested);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
        manager.Last.Should().BeNull("no window may be opened over a directory outside the content root");
    }

    [Fact]
    public async Task ContentDirectory_SymlinkInsideContentRoot_PointingOutside_IsRejected()
    {
        var link = Path.Combine(_root, "link");
        try
        {
            Directory.CreateSymbolicLink(link, _outside);
        }
        catch (UnauthorizedAccessException)
        {
            return; // symlink creation needs a privilege on some Windows hosts
        }

        var (dispatcher, manager) = Build(new RynOptions { ContentDirectory = _root });

        var act = () => Open(dispatcher, "link");

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
        manager.Last.Should().BeNull();
    }

    [Fact]
    public async Task ContentDirectory_WithoutAppContentRoot_IsRejected()
    {
        var (dispatcher, manager) = Build(new RynOptions { Url = new Uri("https://example.com/") });

        var act = () => Open(dispatcher, _root);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
        manager.Last.Should().BeNull();
    }

    private static async Task Open(RynCommandDispatcher dispatcher, string contentDirectory)
    {
        var args = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(args))
        {
            writer.WriteStartObject();
            writer.WriteString("contentDirectory", contentDirectory);
            writer.WriteEndObject();
        }

        await dispatcher.DispatchAsync("window.open", args.WrittenMemory).ConfigureAwait(false);
    }

    private static (RynCommandDispatcher Dispatcher, CapturingWindowManager Manager) Build(RynOptions appOptions)
    {
        var window = Substitute.For<IRynWindow>();
        var manager = new CapturingWindowManager(window);
        var services = new ServiceCollection();
        services.AddSingleton(new CurrentWindowAccessor(new NativeApplicationAccessor()));
        services.AddSingleton<IRynWindowManager>(manager);
        services.AddSingleton(appOptions);
        services.AddWindowCommands();
        var provider = services.BuildServiceProvider();
        return (new RynCommandDispatcher(provider.GetServices<ICommandRouter>().ToArray(), provider,
            RynCapabilities.AllowAll()), manager);
    }

    private sealed class CapturingWindowManager(IRynWindow window) : IRynWindowManager
    {
        public RynWindowOptions? Last { get; private set; }
        public IReadOnlyList<IRynWindow> Windows => [window];

        public IRynWindow OpenWindow(RynWindowOptions options)
        {
            Last = options;
            return window;
        }

        public Task<IRynWindow> OpenWindowAsync(RynWindowOptions options) => Task.FromResult(OpenWindow(options));
    }
}
