using Uninstaller.Core.Diagnostics;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Diagnostics;

/// <summary>F-086 FR-8, AC-5 and the "Safety" section: only the strict name, one level, no links, one deletion primitive.</summary>
public sealed class LogRetentionTests
{
    private const string Logs = LogWorld.Logs;
    private static readonly DateOnly Today = new(2026, 12, 7);

    [Fact]
    public void Cleanup_DeletesOnlyTheFileOlderThan14Days_AC5()
    {
        var files = new FakeFileSystem();
        files.AddFile($@"{Logs}\app-20261122.log", "15 days old") // deleted
            .AddFile($@"{Logs}\app-20261123.log", "14 days old")
            .AddFile($@"{Logs}\app-20261207.log", "today")
            .AddFile($@"{Logs}\notes.txt", "n")
            .AddFile($@"{Logs}\app-old.log", "o")
            .AddFile($@"{Logs}\archive\app-20200101.log", "inside a subfolder")
            .AddFile(@"D:\Outside\keep.txt", "target of the junction")
            .AddJunction($@"{Logs}\app-20200102.log", @"D:\Outside");
        var log = new ListLogger<LogRetentionTests>();

        var deleted = LogRetention.Cleanup(files, Logs, Today, log);

        Assert.Equal(1, deleted);
        var removal = Assert.Single(files.Log.Removals);
        Assert.Equal(MutationKind.DeleteFile, removal.Kind);
        Assert.Equal($@"{Logs}\app-20261122.log", removal.Target, ignoreCase: true);
        foreach (var kept in new[] { "app-20261123.log", "app-20261207.log", "notes.txt", "app-old.log", @"archive\app-20200101.log", "app-20200102.log" })
        {
            Assert.True(files.Exists($@"{Logs}\{kept}"), kept);
        }

        Assert.True(files.Exists(@"D:\Outside\keep.txt"));
        Assert.DoesNotContain(files.Log.All, m => m.Target.StartsWith(@"D:\Outside", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("app-20261307.log")] // not a date
    [InlineData("app-20270101.log")] // the clock was moved back: a future date is never "old"
    [InlineData("APP-20200101.LOG")] // the pattern is exact (lower case)
    [InlineData("app-20200101.log.bak")]
    [InlineData("xapp-20200101.log")]
    [InlineData("app-2020010.log")]
    [InlineData("app-٢٠٢٠٠١٠١.log")] // non-ASCII digits
    public void Cleanup_NameOutsideThePatternOrDate_IsNeverDeleted(string name)
    {
        var files = new FakeFileSystem().AddFile($@"{Logs}\{name}", "x");

        LogRetention.Cleanup(files, Logs, Today, new ListLogger<LogRetentionTests>());

        Assert.Empty(files.Log.Removals);
        Assert.True(files.Exists($@"{Logs}\{name}"));
    }

    [Fact]
    public void Cleanup_BusyFile_IsWarnedAndTheNextOneStillDeleted()
    {
        var files = new FakeFileSystem()
            .AddFile($@"{Logs}\app-20200101.log", "busy")
            .AddFile($@"{Logs}\app-20200102.log", "free")
            .MarkBusy($@"{Logs}\app-20200101.log");
        var log = new ListLogger<LogRetentionTests>();

        var deleted = LogRetention.Cleanup(files, Logs, Today, log);

        Assert.Equal(1, deleted);
        Assert.Single(log.Warnings);
        Assert.True(files.Exists($@"{Logs}\app-20200101.log"));
        Assert.False(files.Exists($@"{Logs}\app-20200102.log"));
    }

    [Fact]
    public void Cleanup_LogsFolderIsJunction_ChangesNothing()
    {
        var files = new FakeFileSystem()
            .AddFile(@"D:\Elsewhere\app-20200101.log", "x")
            .AddJunction(Logs, @"D:\Elsewhere");
        var log = new ListLogger<LogRetentionTests>();

        var deleted = LogRetention.Cleanup(files, Logs, Today, log);

        Assert.Equal(0, deleted);
        Assert.True(files.Log.IsEmpty);
        Assert.True(files.Exists(@"D:\Elsewhere\app-20200101.log"));
    }
}
