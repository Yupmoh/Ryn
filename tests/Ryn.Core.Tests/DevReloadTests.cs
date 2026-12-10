using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Ryn.Core.Internal;
using Xunit;

namespace Ryn.Core.Tests;

/// <summary>
/// The dev-only reload channel (`ryn dev` → running app, CMP-07): handshake parsing, the debug-host
/// release gate, and the loopback listener's token check. These are the security-relevant edges, so
/// each gate condition gets its own test.
/// </summary>
public sealed class DevReloadTests
{
    private static Dictionary<string, string?> Env(params (string Key, string? Value)[] entries) =>
        entries.ToDictionary(e => e.Key, e => e.Value);

    private static string ValidToken => new('a', 32);

    [Fact]
    public void ReadSettings_MissingVariables_ReturnsNull()
    {
        var env = Env(("RYN_DEV_RELOAD_PORT", null), ("RYN_DEV_RELOAD_TOKEN", null));

        DevReload.ReadSettings(env.GetValueOrDefault).Should().BeNull();
    }

    [Fact]
    public void ReadSettings_TokenOnly_ReturnsNull()
    {
        var env = Env(("RYN_DEV_RELOAD_PORT", null), ("RYN_DEV_RELOAD_TOKEN", ValidToken));

        DevReload.ReadSettings(env.GetValueOrDefault).Should().BeNull();
    }

    [Fact]
    public void ReadSettings_ValidHandshake_ParsesPortAndToken()
    {
        var env = Env(("RYN_DEV_RELOAD_PORT", "49152"), ("RYN_DEV_RELOAD_TOKEN", ValidToken));

        var settings = DevReload.ReadSettings(env.GetValueOrDefault);

        settings.Should().NotBeNull();
        settings!.Value.Port.Should().Be(49152);
        settings.Value.Token.Should().Be(ValidToken);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("65536")]
    [InlineData("not-a-number")]
    public void ReadSettings_MalformedPort_ReturnsNull(string port)
    {
        var env = Env(("RYN_DEV_RELOAD_PORT", port), ("RYN_DEV_RELOAD_TOKEN", ValidToken));

        DevReload.ReadSettings(env.GetValueOrDefault).Should().BeNull();
    }

    [Fact]
    public void ReadSettings_EmptyToken_ReturnsNull()
    {
        var env = Env(("RYN_DEV_RELOAD_PORT", "49152"), ("RYN_DEV_RELOAD_TOKEN", ""));

        DevReload.ReadSettings(env.GetValueOrDefault).Should().BeNull();
    }

    [Fact]
    public void IsDebugHost_DebugAssembly_ReturnsTrue()
    {
        // Test assemblies are built Debug: the entry-assembly DebuggableAttribute check must accept them.
        DevReload.IsDebugHost(() => typeof(DevReloadTests).Assembly).Should().BeTrue();
    }

    [Fact]
    public void IsDebugHost_ReleaseAssembly_ReturnsFalse()
    {
        // A shipped Release build has no DebuggableAttribute (or the optimizer enabled), the reload
        // listener must never start there, even when someone sets the dev variables by hand.
        // System.Private.CoreLib is a Release-built assembly and exercises exactly that path.
        DevReload.IsDebugHost(() => typeof(object).Assembly).Should().BeFalse();
    }

    [Fact]
    public void ReadDevUrl_Unset_ReturnsNull()
    {
        DevReload.ReadDevUrl(_ => null).Should().BeNull();
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://localhost:5173")]
    [InlineData("/relative/path")]
    public void ReadDevUrl_InvalidOrNonHttp_ReturnsNull(string value)
    {
        DevReload.ReadDevUrl(_ => value).Should().BeNull();
    }

    [Fact]
    public void ReadDevUrl_ValidHttpUrl_Parses()
    {
        var url = DevReload.ReadDevUrl(_ => "http://localhost:5173/");

        url.Should().NotBeNull();
        url!.AbsoluteUri.Should().Be("http://localhost:5173/");
    }

    [Fact]
    public async Task TryStart_AuthorizedToken_InvokesReloadAndRepliesOk()
    {
        var port = FreePort();
        var env = Env(
            ("RYN_DEV_RELOAD_PORT", port.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ("RYN_DEV_RELOAD_TOKEN", ValidToken));
        var reloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var listener = DevReloadListener.TryStart(
            () => reloaded.TrySetResult(),
            env.GetValueOrDefault,
            () => typeof(DevReloadTests).Assembly);
        listener.Should().NotBeNull("a debug host with the dev handshake must open the channel");

        var reply = Request(port, ValidToken);

        reply.Should().Be("OK");
        reloaded.Task.IsCompleted.Should().BeTrue("an authorized request must trigger the reload");
    }

    [Fact]
    public async Task TryStart_WrongToken_RepliesDeniedAndDoesNotReload()
    {
        var port = FreePort();
        var env = Env(
            ("RYN_DEV_RELOAD_PORT", port.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ("RYN_DEV_RELOAD_TOKEN", ValidToken));
        var reloadInvoked = false;

        using var listener = DevReloadListener.TryStart(
            () => reloadInvoked = true,
            env.GetValueOrDefault,
            () => typeof(DevReloadTests).Assembly);
        listener.Should().NotBeNull();

        var reply = Request(port, new string('b', 32));

        reply.Should().Be("DENIED");
        reloadInvoked.Should().BeFalse("an unauthorized request must never trigger a reload");
    }

    [Fact]
    public void TryStart_MissingHandshake_ReturnsNull()
    {
        using var listener = DevReloadListener.TryStart(
            () => { },
            new Dictionary<string, string?>().GetValueOrDefault,
            () => typeof(DevReloadTests).Assembly);

        listener.Should().BeNull("an app not launched by ryn dev must not open a listener");
    }

    [Fact]
    public void TryStart_ReleaseBuild_ReturnsNullEvenWithHandshake()
    {
        var env = Env(
            ("RYN_DEV_RELOAD_PORT", "49152"),
            ("RYN_DEV_RELOAD_TOKEN", ValidToken));

        using var listener = DevReloadListener.TryStart(
            () => { },
            env.GetValueOrDefault,
            // Simulate the entry assembly of a shipped Release build.
            () => typeof(object).Assembly);

        listener.Should().BeNull("a Release build must ignore the dev variables entirely");
    }

    /// <summary>Connects to the listener, presents <paramref name="token"/>, and reads the reply line.</summary>
    private static string Request(int port, string token)
    {
        using var client = new TcpClient();
        client.Connect("127.0.0.1", port);
        using var stream = client.GetStream();
        client.SendTimeout = 2_000;
        client.ReceiveTimeout = 2_000;

        stream.Write(Encoding.ASCII.GetBytes(token + "\n"));

        var buffer = new byte[16];
        var read = stream.Read(buffer);
        return Encoding.ASCII.GetString(buffer, 0, read).TrimEnd('\n');
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }
}
