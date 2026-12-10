using System.Text.Json;
using FluentAssertions;
using Ryn.Plugins.Store;
using Xunit;

namespace Ryn.Plugins.Tests;

/// <summary>
/// Store plugin acceptance: crash-safe atomic writes (temp + fsync + rename with .bak recovery),
/// corrupt-file preservation and error surfacing, strict name validation (no path traversal),
/// size limits, debounced flushes, thread safety, and the change event.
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
        var service = new StoreService(options, dataDirectory: dir ?? _dir);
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
    [InlineData("Store_2")]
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
