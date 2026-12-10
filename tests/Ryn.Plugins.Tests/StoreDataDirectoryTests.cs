using FluentAssertions;
using Ryn.Plugins.Store;
using Xunit;

namespace Ryn.Plugins.Tests;

/// <summary>
/// A relative <see cref="StoreOptions.DataDirectory"/> is anchored to the app directory
/// (<see cref="AppContext.BaseDirectory"/>), never the launch-dependent current directory, which would otherwise
/// decide where app state is read from and written to. Runs with the CWD moved to a temp directory holding a
/// planted store; the collection is non-parallel because the CWD is process-wide.
/// </summary>
[Collection(CurrentDirectoryIsolation.Name)]
public sealed class StoreDataDirectoryTests : IDisposable
{
    private readonly string _originalCwd = Directory.GetCurrentDirectory();
    private readonly string _storeDir = $"ryn-store-{Guid.NewGuid():N}";
    private readonly string _tempCwd;
    private readonly string _appStoreDir;

    public StoreDataDirectoryTests()
    {
        _tempCwd = Path.Combine(Path.GetTempPath(), $"ryn-cwd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_tempCwd, _storeDir));
        File.WriteAllText(Path.Combine(_tempCwd, _storeDir, "settings.json"), """{ "theme": "planted" }""");
        _appStoreDir = Path.Combine(AppContext.BaseDirectory, _storeDir);
        Directory.SetCurrentDirectory(_tempCwd);
    }

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_originalCwd);
        Directory.Delete(_tempCwd, recursive: true);
        if (Directory.Exists(_appStoreDir))
            Directory.Delete(_appStoreDir, recursive: true);
    }

    [Fact]
    public void RelativeDataDirectory_IsAnchoredToAppDirectory()
    {
        using (var store = new StoreService(new StoreOptions { DataDirectory = _storeDir }))
        {
            store.Get("settings", "theme").Should().BeNull("the planted store in the launch directory must not be read");
            store.Set("settings", "theme", "\"dark\"");
            store.FlushNow("settings");
        }

        File.Exists(Path.Combine(_appStoreDir, "settings.json")).Should().BeTrue();
        File.ReadAllText(Path.Combine(_tempCwd, _storeDir, "settings.json")).Should().Contain("planted");
    }
}
