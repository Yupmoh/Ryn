using FluentAssertions;
using Ryn.Cli.Commands;
using Xunit;

namespace Ryn.Cli.Tests;

/// <summary>
/// The wwwroot mirror `ryn dev` runs before each in-place reload. Its "did anything change" answer gates
/// the reload: on macOS, copying a file raises a change event for the source, so a sync that re-copied
/// unchanged files fed the watcher its own echo and reloaded the page several times a second, forever.
/// </summary>
public sealed class DevFrontendSyncTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ryn-dev-sync-");

    private string Source => Path.Combine(_root.FullName, "wwwroot");

    private string Target => Path.Combine(_root.FullName, "bin", "wwwroot");

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public void Sync_UnchangedTree_ReportsNoChangeAndCopiesNothing()
    {
        WriteSource("index.html", "<p>one</p>");
        WriteSource(Path.Combine("css", "app.css"), "body {}");
        DevCommand.SyncFrontendFiles(Source, Target).Should().BeTrue();
        var copied = new FileInfo(Path.Combine(Target, "index.html"));
        var copiedWrite = copied.LastWriteTimeUtc;
        var copiedCreation = copied.CreationTimeUtc;

        // The watcher echo of that first sync: nothing differs, so there must be nothing to reload.
        DevCommand.SyncFrontendFiles(Source, Target).Should().BeFalse();
        DevCommand.SyncFrontendFiles(Source, Target).Should().BeFalse();
        var after = new FileInfo(Path.Combine(Target, "index.html"));
        after.LastWriteTimeUtc.Should().Be(copiedWrite);
        after.CreationTimeUtc.Should().Be(copiedCreation, "an up-to-date file is not copied again");
    }

    [Fact]
    public void Sync_EditedFile_IsCopiedOnceAndReportsChange()
    {
        WriteSource("index.html", "<p>one</p>");
        DevCommand.SyncFrontendFiles(Source, Target);

        WriteSource("index.html", "<p>two, longer</p>");

        DevCommand.SyncFrontendFiles(Source, Target).Should().BeTrue();
        File.ReadAllText(Path.Combine(Target, "index.html")).Should().Be("<p>two, longer</p>");
        DevCommand.SyncFrontendFiles(Source, Target).Should().BeFalse();
    }

    [Fact]
    public void Sync_SameLengthEditWithNewTimestamp_IsCopied()
    {
        WriteSource("index.html", "<p>one</p>");
        DevCommand.SyncFrontendFiles(Source, Target);

        WriteSource("index.html", "<p>two</p>");
        File.SetLastWriteTimeUtc(Path.Combine(Source, "index.html"), DateTime.UtcNow.AddSeconds(5));

        DevCommand.SyncFrontendFiles(Source, Target).Should().BeTrue();
        File.ReadAllText(Path.Combine(Target, "index.html")).Should().Be("<p>two</p>");
    }

    [Fact]
    public void Sync_RemovedFileAndDirectory_AreDeletedFromTheOutput()
    {
        WriteSource("index.html", "<p>one</p>");
        WriteSource(Path.Combine("img", "logo.svg"), "<svg/>");
        DevCommand.SyncFrontendFiles(Source, Target);

        Directory.Delete(Path.Combine(Source, "img"), recursive: true);

        DevCommand.SyncFrontendFiles(Source, Target).Should().BeTrue();
        Directory.Exists(Path.Combine(Target, "img")).Should().BeFalse();
        File.Exists(Path.Combine(Target, "index.html")).Should().BeTrue();
        DevCommand.SyncFrontendFiles(Source, Target).Should().BeFalse();
    }

    [Fact]
    public void Sync_RemovedWwwroot_ClearsTheOutputOnce()
    {
        WriteSource("index.html", "<p>one</p>");
        DevCommand.SyncFrontendFiles(Source, Target);

        Directory.Delete(Source, recursive: true);

        DevCommand.SyncFrontendFiles(Source, Target).Should().BeTrue();
        Directory.Exists(Target).Should().BeFalse();
        DevCommand.SyncFrontendFiles(Source, Target).Should().BeFalse();
    }

    private void WriteSource(string relativePath, string content)
    {
        var path = Path.Combine(Source, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
