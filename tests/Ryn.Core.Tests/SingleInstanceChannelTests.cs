using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Ryn.Core;
using Ryn.Core.Internal;
using Xunit;

namespace Ryn.Core.Tests;

public sealed class SingleInstanceChannelTests : IDisposable
{
    // Short by design: the socket lives under it and macOS limits AF_UNIX paths to 104 bytes.
    private readonly string _directory = Path.Combine("/tmp", "ryn-si-test-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly ConcurrentQueue<ForwardedLaunch> _delivered = new();

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    private static ForwardedLaunch Launch(string tag) => new([$"--arg-{tag}"], $"/work/{tag}");

    private SingleInstanceChannel? Claim(string appId, string tag, Action<ForwardedLaunch>? onForward = null) =>
        SingleInstanceChannel.Claim(appId, Launch(tag), onForward ?? _delivered.Enqueue, directoryOverride: _directory);

    private bool WaitForDeliveries(int count) =>
        SpinWait.SpinUntil(() => _delivered.Count >= count, TimeSpan.FromSeconds(10));

    private static byte[] Frame(byte[] payload)
    {
        var frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, payload.Length);
        payload.CopyTo(frame, 4);
        return frame;
    }

    /// <summary>Sends raw bytes to the primary and returns its one-byte answer (0 when it hung up).</summary>
    private static byte Exchange(string socketPath, byte[] bytes)
    {
        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        client.ReceiveTimeout = 10_000;
        client.Connect(new UnixDomainSocketEndPoint(socketPath));
        client.Send(bytes);
        var ack = new byte[1];
        return client.Receive(ack) == 1 ? ack[0] : (byte)0;
    }

    [SupportedOSPlatformGuard("macos")]
    [SupportedOSPlatformGuard("linux")]
    private static bool IsUnix => OperatingSystem.IsMacOS() || OperatingSystem.IsLinux();

    [Fact]
    public void Claim_FirstLaunchIsPrimaryAndALaterLaunchHandsOverItsArgsAndCwd()
    {
        if (!IsUnix) return;

        using var primary = Claim("test.claim", "primary");
        primary.Should().NotBeNull();
        primary!.IsPrimary.Should().BeTrue();
        primary.IsDegraded.Should().BeFalse();

        Claim("test.claim", "second").Should().BeNull("a running primary answered, so the caller exits");

        WaitForDeliveries(1).Should().BeTrue();
        var launch = _delivered.Should().ContainSingle().Subject;
        launch.Args.Should().Equal("--arg-second");
        launch.WorkingDirectory.Should().Be("/work/second");
    }

    [Fact]
    public void Claim_DifferentAppIdsElectSeparately()
    {
        if (!IsUnix) return;

        using var first = Claim("test.app.one", "one");
        using var second = Claim("test.app.two", "two");
        first!.IsPrimary.Should().BeTrue();
        second!.IsPrimary.Should().BeTrue();
    }

    [Fact]
    public void Claim_LockFileIsCreatedOwnerOnlyAndAnExistingHeldLockReportsHeld()
    {
        if (!IsUnix) return;

        // Regression: a fixed-arity P/Invoke of variadic open(2) created the lock file with a garbage mode
        // on Apple arm64, so every later launch failed to reopen it and fell back to multi-instance.
        Directory.CreateDirectory(_directory);
        var lockPath = Path.Combine(_directory, "probe.lock");
        UnixFileLock.TryAcquire(lockPath, out var held).Should().Be(UnixLockOutcome.Acquired);
        using (held)
        {
            File.GetUnixFileMode(lockPath).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var outcome = UnixFileLock.TryAcquire(lockPath, out var contender);
            contender?.Dispose();
            outcome.Should().Be(UnixLockOutcome.HeldByOther);
            contender.Should().BeNull();
        }

        UnixFileLock.TryAcquire(lockPath, out var reacquired).Should().Be(UnixLockOutcome.Acquired);
        reacquired!.Dispose();
    }

    [Fact]
    public void Claim_RecoversTheStaleSocketOfACrashedPrimary()
    {
        if (!IsUnix) return;

        var crashed = Claim("test.crash", "a")!;
        var socketPath = crashed.Endpoint;
        // SIGKILL releases the lock and leaves the socket file; Dispose plus a recreated leftover file is the
        // same on-disk state.
        crashed.Dispose();
        LeaveStaleSocket(socketPath);
        var connect = () =>
        {
            using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            probe.Connect(new UnixDomainSocketEndPoint(socketPath));
        };
        connect.Should().Throw<SocketException>("nothing listens on the leftover socket");

        using var recovered = Claim("test.crash", "b");
        recovered!.IsPrimary.Should().BeTrue("the next launch takes the freed lock and replaces the stale socket");

        Claim("test.crash", "c").Should().BeNull();
        WaitForDeliveries(1).Should().BeTrue();
        _delivered.Should().ContainSingle().Which.Args.Should().Equal("--arg-c");

        recovered.Dispose();
        File.Exists(socketPath).Should().BeFalse("a graceful shutdown removes the socket while still holding the lock");
    }

    /// <summary>
    /// Puts an unserved socket file at <paramref name="path"/>, as a SIGKILLed primary leaves behind. .NET
    /// unlinks a bound socket's path when the socket is disposed, so the socket is bound elsewhere and its
    /// file renamed into place first.
    /// </summary>
    private static void LeaveStaleSocket(string path)
    {
        var temporary = path + ".bound";
        using (var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            socket.Bind(new UnixDomainSocketEndPoint(temporary));
            File.Move(temporary, path, overwrite: true);
        }

        File.Exists(path).Should().BeTrue();
    }

    [Fact]
    public void Race_TenSimultaneousClaimsElectExactlyOnePrimary()
    {
        if (!IsUnix) return;

        var results = new SingleInstanceChannel?[10];
        using var start = new ManualResetEventSlim();
        var threads = Enumerable.Range(0, 10).Select(i => new Thread(() =>
        {
            start.Wait();
            results[i] = Claim("test.race", $"racer-{i}");
        })).ToArray();

        foreach (var thread in threads) thread.Start();
        start.Set();
        foreach (var thread in threads) thread.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();

        var primaries = results.Where(r => r is not null).ToArray();
        try
        {
            primaries.Should().ContainSingle("the election yields exactly one primary")
                .Which!.IsPrimary.Should().BeTrue();
            WaitForDeliveries(9).Should().BeTrue("the other nine launches hand over to the primary");
            _delivered.Select(l => l.Args.Single()).Should().OnlyHaveUniqueItems().And.HaveCount(9);
        }
        finally
        {
            foreach (var channel in primaries) channel!.Dispose();
        }
    }

    [Fact]
    public void Primary_RefusesOversizedMalformedAndNullArgumentPayloads()
    {
        if (!IsUnix) return;

        using var primary = Claim("test.payloads", "primary")!;

        var oversizedHeader = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(oversizedHeader, SingleInstanceChannel.MaxPayloadBytes + 1);
        Exchange(primary.Endpoint, oversizedHeader).Should().Be(SingleInstanceChannel.AckRefused);
        Exchange(primary.Endpoint, Frame(Encoding.UTF8.GetBytes("not json"))).Should().Be(SingleInstanceChannel.AckRefused);
        Exchange(primary.Endpoint, Frame(Encoding.UTF8.GetBytes("""{"args":["a",null],"workingDirectory":"/"}""")))
            .Should().Be(SingleInstanceChannel.AckRefused);

        Exchange(primary.Endpoint, Frame(Encoding.UTF8.GetBytes("""{"args":["ok"],"workingDirectory":"/w"}""")))
            .Should().Be(SingleInstanceChannel.AckAccepted);
        WaitForDeliveries(1).Should().BeTrue();
        _delivered.Should().ContainSingle().Which.Args.Should().Equal("ok");
    }

    [Fact]
    public void Primary_StalledConnectionDoesNotBlockLaterLaunches()
    {
        if (!IsUnix) return;

        using var primary = Claim("test.stall", "primary")!;
        using var stalled = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        stalled.Connect(new UnixDomainSocketEndPoint(primary.Endpoint));

        var clock = Stopwatch.StartNew();
        Claim("test.stall", "late").Should().BeNull("the primary drops the stalled peer after its deadline");
        clock.Elapsed.Should().BeLessThan(SingleInstanceChannel.ClaimTimeout);
        WaitForDeliveries(1).Should().BeTrue();
        _delivered.Should().ContainSingle().Which.Args.Should().Equal("--arg-late");
    }

    [Fact]
    public void Primary_KeepsServingAfterAHandlerThrows()
    {
        if (!IsUnix) return;

        var calls = 0;
        using var primary = Claim("test.throw", "primary", _ =>
        {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException("handler failure");
        })!;

        Claim("test.throw", "one").Should().BeNull();
        Claim("test.throw", "two").Should().BeNull();
        SpinWait.SpinUntil(() => Volatile.Read(ref calls) == 2, TimeSpan.FromSeconds(10)).Should().BeTrue();
    }

    [Fact]
    public void Dispose_StopsServingPromptlyAndFreesTheElection()
    {
        if (!IsUnix) return;

        var primary = Claim("test.dispose", "primary")!;
        var clock = Stopwatch.StartNew();
        primary.Dispose();
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1), "closing the listener wakes the accept thread");

        using var next = Claim("test.dispose", "next");
        next!.IsPrimary.Should().BeTrue();
    }

    [Fact]
    public void Directory_IsTightenedToOwnerOnly()
    {
        if (!IsUnix) return;

        Directory.CreateDirectory(_directory);
        File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        using var primary = Claim("test.mode", "primary")!;
        File.GetUnixFileMode(_directory).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.GetUnixFileMode(primary.Endpoint).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public void Directory_SymlinkIsRefused()
    {
        if (!IsUnix) return;

        var target = _directory + "-target";
        Directory.CreateDirectory(target);
        try
        {
            Directory.CreateSymbolicLink(_directory, target);
            using var channel = Claim("test.symlink", "primary");
            channel!.IsDegraded.Should().BeTrue("a symlinked directory could point at another user's directory");
            channel.IsPrimary.Should().BeFalse();
        }
        finally
        {
            File.Delete(_directory);
            Directory.Delete(target, recursive: true);
        }
    }

    [Fact]
    public void AppId_IsHashedSoPathCharactersCannotEscapeTheDirectory()
    {
        if (!IsUnix) return;

        using var primary = Claim("../../escape/me", "primary")!;
        Path.GetDirectoryName(primary.Endpoint).Should().Be(_directory);
        Path.GetFileName(primary.Endpoint).Should().MatchRegex("^[0-9A-F]{16}\\.sock$");
    }

    [Fact]
    public async Task PeerCredentials_SameUserConnectionIsAccepted()
    {
        if (!IsUnix) return;

        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "peer.sock");
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen(1);
        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var connect = client.ConnectAsync(new UnixDomainSocketEndPoint(path));
        using var server = await listener.AcceptAsync();
        await connect.WaitAsync(TimeSpan.FromSeconds(5));

        UnixPeerCredentials.IsSameUser(server).Should().BeTrue();
    }
}

public sealed class SingleInstanceApplicationTests
{
    [Fact]
    public void UseSingleInstance_ExplicitIdIsUsed()
    {
        var app = RynApplication.CreateBuilder().UseSingleInstance("com.example.myapp").Build();
        app.Services.GetRequiredService<RynOptions>().SingleInstanceId.Should().Be("com.example.myapp");
    }

    [Fact]
    public void UseSingleInstance_DefaultsToAnApplicationIdTheAppSet()
    {
        var app = RynApplication.CreateBuilder()
            .ConfigureOptions(options => options.ApplicationId = "com.example.custom")
            .UseSingleInstance()
            .Build();
        app.Services.GetRequiredService<RynOptions>().SingleInstanceId.Should().Be("com.example.custom");
    }

    [Fact]
    public void UseSingleInstance_WithoutAnApplicationIdUsesTheEntryAssemblyNotTheSharedDefault()
    {
        var app = RynApplication.CreateBuilder().UseSingleInstance().Build();
        var id = app.Services.GetRequiredService<RynOptions>().SingleInstanceId;
        id.Should().NotBe(RynOptions.DefaultApplicationId);
        id.Should().Be(System.Reflection.Assembly.GetEntryAssembly()!.GetName().Name);
    }

    [Fact]
    public void AppUniqueId_TwoAppsWithTheDefaultApplicationIdGetDifferentKeysAndAnExplicitIdWins()
    {
        // Both apps leave ApplicationId at the shared "com.ryn.app"; keyed by that they would elect each other
        // (the second app would never open) and share window state, store and sidecar-lock directories.
        var first = new RynOptions().ResolveAppUniqueId("FirstApp");
        var second = new RynOptions().ResolveAppUniqueId("SecondApp");
        first.Should().Be("FirstApp");
        second.Should().Be("SecondApp");

        new RynOptions { ApplicationId = "com.example.set" }.ResolveAppUniqueId("FirstApp").Should().Be("com.example.set");
        new RynOptions().ResolveAppUniqueId(null).Should().Be(RynOptions.DefaultApplicationId,
            "without an entry assembly there is nothing more specific than the application id");
        new RynOptions().AppUniqueId.Should().Be(System.Reflection.Assembly.GetEntryAssembly()!.GetName().Name);
        new RynOptions { ApplicationId = "com.example.set" }.AppUniqueId.Should().Be("com.example.set");
    }

    [Fact]
    public void ValidateOptions_WhitespaceIdFailsFast()
    {
        var builder = RynApplication.CreateBuilder();
        builder.Options.SingleInstanceId = "   ";
        var act = () => builder.Build();
        act.Should().Throw<InvalidOperationException>().WithMessage("*SingleInstanceId*");
    }

    [Fact]
    public void SecondInstance_RaisesTheEventAndADeclaredDeepLink()
    {
        var app = RynApplication.CreateBuilder()
            .ConfigureOptions(options => options.DeepLinkSchemes.Add("myapp"))
            .Build();
        SecondInstanceEventArgs? received = null;
        Uri? deepLink = null;
        app.SecondInstanceLaunched += (_, e) => received = e;
        app.DeepLinkReceived += (_, e) => deepLink = e.Url;

        app.RaiseSecondInstance(new ForwardedLaunch(["--flag", "myapp://open/42"], "/work"));

        received.Should().NotBeNull();
        received!.Args.Should().Equal("--flag", "myapp://open/42");
        received.WorkingDirectory.Should().Be("/work");
        received.ActivateMainWindow.Should().BeTrue();
        deepLink.Should().Be(new Uri("myapp://open/42"));
    }
}
