using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using FluentAssertions;
using Ryn.Core.Internal;
using Xunit;

namespace Ryn.Core.Tests;

/// <summary>
/// The dev-only reload channel (`ryn dev` → running app, CMP-07): handshake parsing and capture, the
/// debug-host release gate, and the loopback listener's request handling. These are the
/// security-relevant edges, so each gate condition gets its own test.
/// </summary>
public sealed class DevReloadTests
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(5);

    private static Dictionary<string, string?> Env(params (string Key, string? Value)[] entries) =>
        entries.ToDictionary(e => e.Key, e => e.Value);

    private static string ValidToken => new('a', 32);

    /// <summary>
    /// A stand-in entry assembly built the way a Debug app is (JIT optimizer disabled), so the gate and
    /// listener tests hold whether this test project itself is built Debug or Release.
    /// </summary>
    private static readonly Assembly DebugHostAssembly = AssemblyBuilder.DefineDynamicAssembly(
        new AssemblyName("Ryn.DevReloadTests.DebugHost"),
        AssemblyBuilderAccess.Run,
        [
            new CustomAttributeBuilder(
                typeof(DebuggableAttribute).GetConstructor([typeof(DebuggableAttribute.DebuggingModes)])!,
                [DebuggableAttribute.DebuggingModes.Default | DebuggableAttribute.DebuggingModes.DisableOptimizations]),
        ]);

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

        settings.Should().Be(new DevReload.Settings(49152, ValidToken));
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
        // A Debug app's entry assembly carries DebuggableAttribute with the JIT optimizer disabled.
        DevReload.IsDebugHost(() => DebugHostAssembly).Should().BeTrue();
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
    public void IsDebugHost_NoEntryAssembly_ReturnsFalse()
    {
        DevReload.IsDebugHost(() => null).Should().BeFalse();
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

    [Theory]
    [InlineData("https://example.com/")]
    [InlineData("http://example.com:5173/")]
    [InlineData("http://192.168.1.10:5173/")]
    [InlineData("http://localhost.example.com:5173/")]
    [InlineData("https://localhost:5173/")]
    public void ReadDevUrl_NonLoopbackOrHttps_ReturnsNull(string value)
    {
        // The window trusts the dev URL's origin for IPC: a stray RYN_DEV_URL must never point a debug app
        // at a remote origin with the IPC bridge. https loopback is rejected too, because the window only
        // wires IPC for http loopback dev URLs.
        DevReload.ReadDevUrl(_ => value).Should().BeNull();
    }

    [Theory]
    [InlineData("http://localhost:5173/")]
    [InlineData("http://127.0.0.1:3000/")]
    [InlineData("http://[::1]:8080/")]
    public void ReadDevUrl_HttpLoopback_Parses(string value)
    {
        DevReload.ReadDevUrl(_ => value)!.AbsoluteUri.Should().Be(value);
    }

    [Fact]
    public void Capture_ParsesHandshakeAndRemovesEveryVariable()
    {
        var env = Env(
            ("RYN_DEV_RELOAD_PORT", "49152"),
            ("RYN_DEV_RELOAD_TOKEN", ValidToken),
            ("RYN_DEV_URL", "http://localhost:5173/"));

        var handshake = DevReload.Capture(env.GetValueOrDefault, name => env.Remove(name));

        handshake.Reload.Should().Be(new DevReload.Settings(49152, ValidToken));
        handshake.DevUrl!.AbsoluteUri.Should().Be("http://localhost:5173/");
        env.Should().BeEmpty();
    }

    [Fact]
    public void Capture_MalformedHandshake_StillRemovesEveryVariable()
    {
        var env = Env(
            ("RYN_DEV_RELOAD_PORT", "nope"),
            ("RYN_DEV_RELOAD_TOKEN", ValidToken),
            ("RYN_DEV_URL", "https://example.com/"));

        var handshake = DevReload.Capture(env.GetValueOrDefault, name => env.Remove(name));

        handshake.Should().Be(new DevReload.Handshake(null, null));
        env.Should().BeEmpty();
    }

    [Fact]
    public void ProcessCapture_ChildProcessEnvironmentsNoLongerInheritTheHandshake()
    {
        // Settle the once-per-process capture first so it cannot race the variables this test sets.
        _ = DevReload.ProcessHandshake;
        Environment.SetEnvironmentVariable("RYN_DEV_RELOAD_PORT", "49152");
        Environment.SetEnvironmentVariable("RYN_DEV_RELOAD_TOKEN", ValidToken);
        Environment.SetEnvironmentVariable("RYN_DEV_URL", "http://localhost:5173/");
        try
        {
            var handshake = DevReload.Capture(
                Environment.GetEnvironmentVariable,
                name => Environment.SetEnvironmentVariable(name, null));

            handshake.Reload.Should().Be(new DevReload.Settings(49152, ValidToken));
            // Every spawn path builds its child environment from the process environment: Shell commands
            // and sidecars through ProcessStartInfo.Environment, PTY terminals through
            // Environment.GetEnvironmentVariables(). None may still carry the handshake.
            var childEnvironment = new ProcessStartInfo().Environment;
            var processEnvironment = Environment.GetEnvironmentVariables();
            foreach (var name in (string[])["RYN_DEV_RELOAD_PORT", "RYN_DEV_RELOAD_TOKEN", "RYN_DEV_URL"])
            {
                childEnvironment.Should().NotContainKey(name);
                processEnvironment.Contains(name).Should().BeFalse(name);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("RYN_DEV_RELOAD_PORT", null);
            Environment.SetEnvironmentVariable("RYN_DEV_RELOAD_TOKEN", null);
            Environment.SetEnvironmentVariable("RYN_DEV_URL", null);
        }
    }

    [Fact]
    public async Task Listener_AuthorizedToken_InvokesReloadAndRepliesOk()
    {
        var reloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = StartDebugListener(() => reloaded.TrySetResult());

        Request(listener.Port, ValidToken).Should().Be("OK");
        await reloaded.Task.WaitAsync(Generous);
    }

    [Fact]
    public void Listener_WrongToken_RepliesDeniedAndDoesNotReload()
    {
        var reloadInvoked = false;
        using var listener = StartDebugListener(() => reloadInvoked = true);

        Request(listener.Port, new string('b', 32)).Should().Be("DENIED");
        Request(listener.Port, ValidToken[..^1]).Should().Be("DENIED");
        reloadInvoked.Should().BeFalse("an unauthorized request must never trigger a reload");
    }

    [Fact]
    public void Listener_OverLengthRequest_IsDeniedWithoutReload()
    {
        var reloadInvoked = false;
        using var listener = StartDebugListener(() => reloadInvoked = true);

        // A full request budget (128 bytes) with no newline: rejected instead of buffered without bound.
        Exchange(listener.Port, Encoding.ASCII.GetBytes(new string('a', 128))).Should().Be("DENIED");
        reloadInvoked.Should().BeFalse();
    }

    [Fact]
    public void Listener_ReloadCallbackThrows_RepliesFailedAndKeepsServing()
    {
        var calls = 0;
        using var listener = StartDebugListener(() =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                throw new InvalidOperationException("window is gone");
        });

        // A failing reload is reported (so ryn dev restarts the app) and must not end the loop.
        Request(listener.Port, ValidToken).Should().Be("FAILED");
        Request(listener.Port, ValidToken).Should().Be("OK");
        Volatile.Read(ref calls).Should().Be(2);
    }

    [Fact]
    public void Listener_IdleAndFloodingClients_DoNotDelayAnAuthorizedRequest()
    {
        using var listener = StartDebugListener(() => { });
        var idle = new List<TcpClient>();
        try
        {
            // More silent connections than the listener keeps open at once. Served one at a time with a
            // per-connection timeout, these would hold the reply for many seconds.
            for (var i = 0; i < 40; i++)
            {
                var client = new TcpClient();
                idle.Add(client);
                client.Connect(IPAddress.Loopback, listener.Port);
            }

            using var trickler = new TcpClient();
            trickler.Connect(IPAddress.Loopback, listener.Port);
            trickler.GetStream().Write("a"u8);

            var stopwatch = Stopwatch.StartNew();
            Request(listener.Port, ValidToken).Should().Be("OK");
            stopwatch.Elapsed.Should().BeLessThan(Generous);
        }
        finally
        {
            foreach (var client in idle)
                client.Dispose();
        }
    }

    [Fact]
    public void Listener_TricklingClient_IsDisconnectedAtTheRequestDeadline()
    {
        using var listener = StartDebugListener(() => { });
        using var client = new TcpClient();
        client.Connect(IPAddress.Loopback, listener.Port);
        var stream = client.GetStream();
        client.ReceiveTimeout = 250;

        // Keep sending a byte well inside any per-read timeout. The listener's whole-request deadline
        // must still close the connection instead of letting it hold a slot indefinitely.
        var stopwatch = Stopwatch.StartNew();
        var closed = false;
        while (!closed && stopwatch.Elapsed < Generous)
        {
            try
            {
                stream.Write("a"u8);
                var buffer = new byte[16];
                closed = stream.Read(buffer) == 0;
            }
            catch (IOException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.TimedOut or SocketError.WouldBlock })
            {
                // Still open: no reply yet.
            }
            catch (IOException)
            {
                closed = true; // reset by the listener
            }
        }

        closed.Should().BeTrue("a client that never completes its request must be dropped at the deadline");
    }

    [Fact]
    public void Listener_Dispose_StopsAcceptingConnections()
    {
        var listener = StartDebugListener(() => { });
        var port = listener.Port;
        Request(port, ValidToken).Should().Be("OK");

        listener.Dispose();

        var refused = false;
        var stopwatch = Stopwatch.StartNew();
        while (!refused && stopwatch.Elapsed < Generous)
        {
            try
            {
                using var client = new TcpClient();
                client.Connect(IPAddress.Loopback, port);
                Thread.Sleep(50);
            }
            catch (SocketException)
            {
                refused = true;
            }
        }

        refused.Should().BeTrue("a disposed listener must release its port");
    }

    [Fact]
    public void TryStart_MissingHandshake_ReturnsNull()
    {
        using var listener = DevReloadListener.TryStart(() => { }, settings: null, () => DebugHostAssembly);

        listener.Should().BeNull("an app not launched by ryn dev must not open a listener");
    }

    [Fact]
    public void TryStart_ReleaseBuild_ReturnsNullEvenWithHandshake()
    {
        using var listener = DevReloadListener.TryStart(
            () => { },
            new DevReload.Settings(0, ValidToken),
            // Simulate the entry assembly of a shipped Release build.
            () => typeof(object).Assembly);

        listener.Should().BeNull("a Release build must ignore the dev variables entirely");
    }

    [Fact]
    public void TryStart_PortTaken_ReturnsNullInsteadOfThrowing()
    {
        using var squatter = new TcpListener(IPAddress.Loopback, 0);
        squatter.Start();
        var port = ((IPEndPoint)squatter.LocalEndpoint).Port;

        using var listener = DevReloadListener.TryStart(
            () => { },
            new DevReload.Settings(port, ValidToken),
            () => DebugHostAssembly);

        listener.Should().BeNull("a lost bind race must leave the app running without the channel");
    }

    /// <summary>Starts a listener for a debug host on an ephemeral loopback port.</summary>
    private static DevReloadListener StartDebugListener(Action reload) =>
        DevReloadListener.TryStart(reload, new DevReload.Settings(0, ValidToken), () => DebugHostAssembly)
        ?? throw new InvalidOperationException("a debug host with the dev handshake must open the channel");

    /// <summary>Connects to the listener, sends <paramref name="token"/> plus a newline, and reads the reply line.</summary>
    private static string Request(int port, string token) => Exchange(port, Encoding.ASCII.GetBytes(token + "\n"));

    /// <summary>Connects to the listener, sends <paramref name="payload"/>, and reads the reply line.</summary>
    private static string Exchange(int port, byte[] payload)
    {
        using var client = new TcpClient();
        client.Connect(IPAddress.Loopback, port);
        client.SendTimeout = (int)Generous.TotalMilliseconds;
        client.ReceiveTimeout = (int)Generous.TotalMilliseconds;
        using var stream = client.GetStream();
        stream.Write(payload);

        var reply = new List<byte>();
        var buffer = new byte[16];
        int read;
        while ((read = stream.Read(buffer)) > 0)
        {
            reply.AddRange(buffer.AsSpan(0, read));
            if (reply.Contains((byte)'\n'))
                break;
        }

        return Encoding.ASCII.GetString(reply.ToArray()).TrimEnd('\n');
    }
}
