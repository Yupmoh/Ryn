using System.Globalization;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Ryn.Core;
using Ryn.Plugins.Store;
using Xunit;

namespace Ryn.Plugins.Tests;

/// <summary>
/// Store plugin acceptance: crash-safe atomic writes (temp + fsync + replace with .bak recovery),
/// corrupt-file preservation and error surfacing, strict name validation (no path traversal or
/// case/device-name collisions), size limits, debounced flushes that neither lose racing writes nor
/// starve, private file permissions, the default data directory, and the change event.
/// </summary>
public sealed class StorePersistenceTests : IDisposable
{
    private readonly string _dir;
    private readonly List<StoreService> _services = [];

    public StorePersistenceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "ryn-store-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        foreach (var service in _services)
            service.Dispose();
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private StoreService NewService(long maxStoreBytes = 0, long maxValueBytes = 0, int debounceMs = 60, string? dir = null)
    {
        var options = new StoreOptions
        {
            DataDirectory = dir ?? _dir,
            MaxStoreBytes = maxStoreBytes,
            MaxValueBytes = maxValueBytes,
            FlushDebounce = TimeSpan.FromMilliseconds(debounceMs),
        };
        var service = new StoreService(options);
        _services.Add(service);
        return service;
    }

    [Theory]
    [InlineData("../evil")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("store.json")]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("é")]
    [InlineData("Store_2")]   // uppercase: would share a file with "store_2" on case-insensitive disks
    [InlineData("Default")]
    [InlineData("con")]       // Windows device names open the device, not a file
    [InlineData("nul")]
    [InlineData("lpt1")]
    [InlineData("com9")]
    public void Set_RejectsStoreNamesThatCouldTraverse(string name)
    {
        var service = NewService();
        var act = () => service.Set(name, "k", "1");
        act.Should().Throw<ArgumentException>(); // invalid names are refused; the message names the rule
    }

    [Fact]
    public void Set_RejectsOverlongStoreNames()
    {
        var service = NewService();
        var act = () => service.Set(new string('a', 65), "k", "1");
        act.Should().Throw<ArgumentException>();
        service.Set(new string('a', 64), "k", "1"); // 64 is fine
    }

    [Theory]
    [InlineData("default")]
    [InlineData("my-store")]
    [InlineData("store_2")]
    [InlineData("console")]
    public void ValidStoreNames_AreAccepted(string name)
    {
        StoreService.IsValidName(name).Should().BeTrue();
    }

    [Fact]
    public void Flush_WritesValidJson_AndLeavesNoTempFile()
    {
        var service = NewService();
        service.Set("default", "theme", "\"dark\"");
        service.Set("default", "level", "42");
        service.FlushNow("default");

        var path = Path.Combine(_dir, "default.json");
        File.Exists(path).Should().BeTrue();
        File.Exists(path + ".tmp").Should().BeFalse();
        var doc = JsonDocument.Parse(Read(path));
        doc.RootElement.GetProperty("theme").GetString().Should().Be("dark");
        doc.RootElement.GetProperty("level").GetInt32().Should().Be(42);
    }

    [Fact]
    public void Flush_KeepsPreviousFileAsBackup()
    {
        var service = NewService();
        service.Set("default", "k", "\"v1\"");
        service.FlushNow("default");
        service.Set("default", "k", "\"v2\"");
        service.FlushNow("default");

        JsonElement.Parse(Read(Path.Combine(_dir, "default.json"))).GetProperty("k").GetString().Should().Be("v2");
        JsonElement.Parse(Read(Path.Combine(_dir, "default.json.bak"))).GetProperty("k").GetString().Should().Be("v1");
    }

    [Fact]
    public void CrashBetweenRenames_RecoversFromBackup()
    {
        // Simulate the crash window of the rename dance: the primary is gone, the backup holds data.
        File.WriteAllText(Path.Combine(_dir, "saved.json.bak"), """{"score": 7}""");
        var service = NewService();

        service.Get("saved", "score").Should().Be("7");
    }

    [Fact]
    public void DebouncedFlush_CoalescesWrites()
    {
        var service = NewService();
        service.Set("default", "a", "1");
        service.Set("default", "b", "2");
        service.Set("default", "c", "3");

        var path = Path.Combine(_dir, "default.json");
        WaitFor(() => File.Exists(path), TimeSpan.FromSeconds(5)).Should().BeTrue();
        var doc = JsonDocument.Parse(Read(path));
        doc.RootElement.TryGetProperty("a", out _).Should().BeTrue();
        doc.RootElement.TryGetProperty("b", out _).Should().BeTrue();
        doc.RootElement.TryGetProperty("c", out _).Should().BeTrue();
    }

    [Fact]
    public void Dispose_FlushesPendingWrites()
    {
        var service = NewService();
        service.Set("default", "k", "\"v\"");
        service.Dispose();
        _services.Remove(service);

        JsonElement.Parse(Read(Path.Combine(_dir, "default.json"))).GetProperty("k").GetString().Should().Be("v");
    }

    [Fact]
    public void CorruptFile_IsPreservedAndDataRecoversFromBackup()
    {
        var corruptDir = Path.Combine(_dir, "corrupt");
        Directory.CreateDirectory(corruptDir);
        File.WriteAllText(Path.Combine(corruptDir, "notes.json"), "{ this is not json");
        File.WriteAllText(Path.Combine(corruptDir, "notes.json.bak"), """{"title": "recovered"}""");

        var service = NewService(dir: corruptDir);
        service.Has("notes", "probe"); // touch the store: loads lazily and records the load error
        service.Set("notes", "probe", "true");
        service.FlushNow("notes");

        service.LoadErrors.Should().ContainKey("notes");
        service.LoadErrors["notes"].Should().Contain("corrupt");
        service.Get("notes", "title").Should().Be("\"recovered\"");

        // The corrupt original was moved aside, not deleted or overwritten.
        Directory.GetFiles(corruptDir, "notes.json.corrupt-*").Should().HaveCount(1);
        File.ReadAllText(Directory.GetFiles(corruptDir, "notes.json.corrupt-*").Single())
            .Should().Be("{ this is not json");
        // And the recovered store went on to persist successfully.
        JsonElement.Parse(Read(Path.Combine(corruptDir, "notes.json"))).GetProperty("title").GetString()
            .Should().Be("recovered");
    }

    [Fact]
    public void CorruptFileWithoutBackup_KeepsDataAndRefusesWrites()
    {
        var dir = Path.Combine(_dir, "lost");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "wallet.json"), "{ not valid json !!");

        var service = NewService(dir: dir);
        service.Has("wallet", "probe"); // touch the store: loads lazily and records the load error

        service.LoadErrors.Should().ContainKey("wallet");

        var act = () => service.Set("wallet", "coins", "100");
        act.Should().Throw<InvalidOperationException>().WithMessage("*corrupt*");

        // The corrupt original still exists verbatim (preserved under a corrupt-* name).
        Directory.GetFiles(dir, "wallet.json.corrupt-*").Should().HaveCount(1);
        File.ReadAllText(Directory.GetFiles(dir, "wallet.json.corrupt-*").Single())
            .Should().Be("{ not valid json !!");
        File.Exists(Path.Combine(dir, "wallet.json")).Should().BeFalse(); // moved aside, not rewritten
    }

    [Fact]
    public void NonObjectStoreFile_IsTreatedAsCorrupt()
    {
        var dir = Path.Combine(_dir, "array");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "s.json"), "[1,2,3]");
        var service = NewService(dir: dir);
        service.Has("s", "probe"); // touch the store: loads lazily and records the load error
        service.LoadErrors.Should().ContainKey("s");
    }

    [Fact]
    public void Set_RejectsValueOverMaxValueBytes()
    {
        var service = NewService(maxValueBytes: 16);
        var act = () => service.Set("default", "big", "\"" + new string('x', 20) + "\"");
        act.Should().Throw<InvalidOperationException>().WithMessage("*MaxValueBytes*");
        service.Has("default", "big").Should().BeFalse();
    }

    [Fact]
    public void Set_RejectsStoreOverMaxStoreBytes()
    {
        var service = NewService(maxStoreBytes: 64);
        service.Set("default", "k", "\"short\"");
        var act = () => service.Set("default", "big", "\"" + new string('x', 100) + "\"");
        act.Should().Throw<InvalidOperationException>().WithMessage("*MaxStoreBytes*");
        // The rejected write did not corrupt the store.
        service.Get("default", "k").Should().Be("\"short\"");
    }

    [Fact]
    public void Set_RaisesChangeEventWithPayload()
    {
        var service = NewService();
        StoreChange? seen = null;
        service.Changed += change => seen = change;

        service.Set("default", "theme", "{\"mode\":\"dark\"}");

        seen.Should().NotBeNull();
        seen!.Store.Should().Be("default");
        seen.Key.Should().Be("theme");
        seen.ValueJson.Should().Be("{\"mode\":\"dark\"}");
    }

    [Fact]
    public void DeleteAndClear_RaiseEventsWithNullValue()
    {
        var service = NewService();
        var events = new List<StoreChange>();
        service.Changed += events.Add;

        service.Set("default", "k", "1");
        service.Delete("default", "k");
        service.Set("default", "x", "1");
        service.Clear("default");

        events.Should().HaveCount(4);
        events[1].Key.Should().Be("k");
        events[1].ValueJson.Should().BeNull();
        events[3].Key.Should().BeNull();
        events[3].ValueJson.Should().BeNull();
    }

    [Fact]
    public void NoOpSet_DoesNotRaiseEvent()
    {
        var service = NewService();
        service.Set("default", "k", "1");
        var raised = 0;
        service.Changed += _ => raised++;
        service.Set("default", "k", "1");
        raised.Should().Be(0);
    }

    [Fact]
    public async Task ConcurrentSets_FromManyThreads_AllLand()
    {
        var service = NewService();
        var tasks = Enumerable.Range(0, 4).Select(worker => Task.Run(async () =>
        {
            for (var i = 0; i < 50; i++)
            {
                service.Set("default", $"w{worker}-k{i}", i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (i % 10 == 0)
                    await Task.Delay(1);
            }
        }));
        await Task.WhenAll(tasks);
        service.FlushNow("default");

        service.Keys("default").Should().HaveCount(200);
        var doc = JsonDocument.Parse(Read(Path.Combine(_dir, "default.json")));
        doc.RootElement.GetProperty("w3-k49").GetInt32().Should().Be(49);
    }

    [Fact]
    public void AWriteLandingDuringAFlush_IsNotMarkedSaved()
    {
        // Each round starts a flush of a 2 MiB store and lands a write at a growing offset into it,
        // sweeping the in-flight window: a flush must never mark a write it did not include as saved,
        // so the next flush still has to persist it.
        var service = NewService(debounceMs: 60_000);
        var path = Path.Combine(_dir, "default.json");
        string[] padding = ["\"" + new string('x', 2 * 1024 * 1024) + "\"", "\"" + new string('y', 2 * 1024 * 1024) + "\""];
        for (var round = 0; round < 40; round++)
        {
            service.Set("default", "padding", padding[round % 2]);
            var flusher = new Thread(() => service.FlushNow("default"));
            flusher.Start();
            var offset = System.Diagnostics.Stopwatch.StartNew();
            while (offset.Elapsed < TimeSpan.FromMilliseconds(round * 0.2))
                Thread.SpinWait(100);
            service.Set("default", "late", round.ToString(CultureInfo.InvariantCulture));
            flusher.Join();

            service.FlushNow("default");
            using var saved = JsonDocument.Parse(File.ReadAllBytes(path));
            saved.RootElement.GetProperty("late").GetInt32().Should().Be(round, "round {0}", round);
        }
    }

    [Fact]
    public async Task ConcurrentFlushes_AreSerialized_AndReportFailures()
    {
        // Timer, store.flush and disposal can flush one store at the same time; they must take turns
        // on the temp file instead of failing each other (a failure is thrown, never swallowed).
        var service = NewService(debounceMs: 60_000);
        var flushes = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
        {
            service.Set("default", "k" + i.ToString(CultureInfo.InvariantCulture), "\"" + new string('x', 256 * 1024) + "\"");
            service.FlushNow("default");
        })).ToArray();
        await Task.WhenAll(flushes);

        using var saved = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(_dir, "default.json")));
        saved.RootElement.EnumerateObject().Should().HaveCount(8);
    }

    [Fact]
    public void ContinuousWrites_StillReachDiskEveryDebounceWindow()
    {
        // A write every 20 ms with a 100 ms window: later writes must not keep pushing the flush back.
        var service = NewService(debounceMs: 100);
        var path = Path.Combine(_dir, "default.json");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var tick = 0;
        while (!File.Exists(path) && watch.Elapsed < TimeSpan.FromSeconds(3))
        {
            service.Set("default", "tick", (tick++).ToString(CultureInfo.InvariantCulture));
            Thread.Sleep(20);
        }

        File.Exists(path).Should().BeTrue("a flush must land while the writes keep coming");
    }

    [Fact]
    public void Clear_PersistsAnEmptyStore_AndTheDataStaysCleared()
    {
        var service = NewService();
        service.Set("default", "a", "1");
        service.FlushNow("default");
        service.Set("default", "b", "2");
        service.FlushNow("default"); // the .bak now holds {"a":1}
        service.Clear("default");
        service.Dispose();
        _services.Remove(service);

        Read(Path.Combine(_dir, "default.json")).Should().Be("{}");
        var reloaded = NewService();
        reloaded.Keys("default").Should().BeEmpty();
        reloaded.LoadErrors.Should().BeEmpty();
    }

    [Fact]
    public void MaxValueBytes_CountsUtf8Bytes()
    {
        var service = NewService(maxValueBytes: 10);
        var act = () => service.Set("default", "k", "\"ééééé\""); // 7 chars, 12 UTF-8 bytes
        act.Should().Throw<InvalidOperationException>().WithMessage("*12 bytes*MaxValueBytes*");
        service.Set("default", "k", "\"éééé\""); // exactly 10 bytes
    }

    [Fact]
    public void OverlyDeepValues_AreRejected_SoTheStoreFileAlwaysReloads()
    {
        var service = NewService();
        var tooDeep = new string('[', 64) + new string(']', 64);
        var act = () => service.Set("default", "deep", tooDeep);
        act.Should().Throw<ArgumentException>().WithMessage("*63 levels*");

        var deepest = new string('[', 63) + new string(']', 63);
        service.Set("default", "deep", deepest);
        service.Dispose();
        _services.Remove(service);

        var reloaded = NewService();
        reloaded.Get("default", "deep").Should().Be(deepest);
        reloaded.LoadErrors.Should().BeEmpty();
    }

    [Fact]
    public void DataDirectoryAndStoreFiles_ArePrivateToTheUser()
    {
        if (OperatingSystem.IsWindows())
            return; // %LOCALAPPDATA% ACLs already keep other users out

        const UnixFileMode ownerRw = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var dir = Path.Combine(_dir, "private");
        Directory.CreateDirectory(dir);
        File.SetUnixFileMode(dir, ownerRw | UnixFileMode.UserExecute | UnixFileMode.GroupRead
            | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute); // a pre-existing 0755 dir

        var service = NewService(dir: dir);
        service.Set("default", "token", "\"secret\"");
        service.FlushNow("default");
        service.Set("default", "token", "\"rotated\"");
        service.FlushNow("default");

        File.GetUnixFileMode(dir).Should().Be(ownerRw | UnixFileMode.UserExecute);
        File.GetUnixFileMode(Path.Combine(dir, "default.json")).Should().Be(ownerRw);
        File.GetUnixFileMode(Path.Combine(dir, "default.json.bak")).Should().Be(ownerRw);
    }

    [Fact]
    public void CorruptFile_ThatCannotBeMovedAside_IsLeftUntouched_AndTheStoreRefusesWrites()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
            return; // relies on a read-only directory blocking rename(2)

        var dir = Path.Combine(_dir, "locked");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "notes.json"), "{ broken");
        File.WriteAllText(Path.Combine(dir, "notes.json.bak"), """{"title":"old"}""");
        var service = NewService(dir: dir);
        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            service.Has("notes", "title"); // touch the store: loads lazily

            service.LoadErrors["notes"].Should().Contain("could not be moved aside");
            var act = () => service.Set("notes", "title", "\"new\"");
            act.Should().Throw<InvalidOperationException>();
        }
        finally
        {
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        service.Dispose();
        _services.Remove(service);
        Read(Path.Combine(dir, "notes.json")).Should().Be("{ broken");
    }

    [Fact]
    public void UnreadableStoreFile_IsLeftUntouched_AndTheStoreRefusesWrites()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
            return; // relies on file permissions blocking the read

        var dir = Path.Combine(_dir, "unreadable");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "prefs.json");
        File.WriteAllText(file, """{"theme":"dark"}""");
        File.WriteAllText(file + ".bak", """{"theme":"light"}""");
        File.SetUnixFileMode(file, UnixFileMode.None);
        try
        {
            var service = NewService(dir: dir);
            // Not "corrupt": nothing is moved aside, the older backup is not served, and no write can
            // replace the file this session.
            service.Has("prefs", "theme").Should().BeFalse();
            service.LoadErrors.Should().ContainKey("prefs");
            var act = () => service.Set("prefs", "theme", "\"blue\"");
            act.Should().Throw<InvalidOperationException>();
            service.Dispose();
            _services.Remove(service);
        }
        finally
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        Read(file).Should().Be("""{"theme":"dark"}""");
        Directory.GetFiles(dir, "prefs.json.corrupt-*").Should().BeEmpty();
    }

    [Fact]
    public void GetCommand_ReturnsNullForAMissingKey()
    {
        var service = NewService();
        var commands = new StoreCommands(service, new StoreOptions());

        commands.Get("missing").ValueKind.Should().Be(JsonValueKind.Null);
        service.Set("default", "k", """{"a":1}""");
        commands.Get("k").GetProperty("a").GetInt32().Should().Be(1);
    }

    [Fact]
    public void DefaultDirectory_UsesTheApplicationIdOnlyWhenTheAppSetsOne()
    {
        // Apps left on the framework's default ApplicationId must not share one store directory.
        var paths = Substitute.For<IRynPaths>();
        paths.LocalAppData.Returns(_dir);
        var entry = Assembly.GetEntryAssembly()?.GetName().Name ?? "app";

        using (var unset = BuildProvider(new RynOptions(), paths))
            unset.GetRequiredService<StoreService>().DataDirectory.Should().Be(Path.Combine(_dir, "Ryn", entry, "store"));

        using (var set = BuildProvider(new RynOptions { ApplicationId = "com.example.notes" }, paths))
            set.GetRequiredService<StoreService>().DataDirectory.Should().Be(Path.Combine(_dir, "Ryn", "com.example.notes", "store"));

        static ServiceProvider BuildProvider(RynOptions options, IRynPaths paths)
        {
            var services = new ServiceCollection();
            services.AddSingleton(options);
            services.AddSingleton(paths);
            services.AddRynStore();
            return services.BuildServiceProvider();
        }
    }

    [Fact]
    public async Task ChangeEvent_ReachesThePage_AndAMissingPageDoesNotFailTheWrite()
    {
        var webView = Substitute.For<IRynWebView>();
        var services = new ServiceCollection();
        services.AddSingleton(webView);
        services.AddRynStore(o => o.DataDirectory = _dir);
        using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<StorePlugin>().InitializeAsync();
        var store = provider.GetRequiredService<StoreService>();

        store.Set("default", "k", "1");
        webView.Received(1).EmitEvent("store.change", """{"store":"default","key":"k","value":1}""");

        // Host code writing before the webview exists (or after it is gone) must still succeed.
        webView.When(w => w.EmitEvent(Arg.Any<string>(), Arg.Any<string>()))
            .Do(_ => throw new InvalidOperationException("The webview is not available yet."));
        var act = () => store.Set("default", "k", "2");
        act.Should().NotThrow();
        store.Get("default", "k").Should().Be("2");
    }

    private static string Read(string path) => File.ReadAllText(path);

    private static bool WaitFor(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return true;
            Thread.Sleep(20);
        }
        return condition();
    }
}
