using Uninstaller.Core.Diagnostics;
using Uninstaller.Core.Tests.Storage;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Qa;

/// <summary>M-1 QA: P-06 safety-1 T-3 (LogRetention edge cases).</summary>
public sealed class QaM1LogRetentionTests
{
    private const string Logs = StorageWorld.Root + @"\logs";
    private static readonly DateOnly Today = new(2026, 12, 7);

    [Fact]
    public void Cleanup_FileSymlinkNamedLikeALog_IsSkipped()
    {
        var files = new FakeFileSystem()
            .AddFile(@"D:\Outside\victim.txt", "victim")
            .AddSymbolicLink($@"{Logs}\app-20200101.log", @"D:\Outside\victim.txt", isDirectory: false);

        var deleted = LogRetention.Cleanup(files, Logs, Today, new ListLogger<QaM1LogRetentionTests>());

        Assert.Equal(0, deleted);
        Assert.Empty(files.Log.Removals);
        Assert.True(files.Exists(@"D:\Outside\victim.txt"));
    }

    [Fact]
    public void Cleanup_RealDirectoryNamedLikeALog_IsSkippedAndItsContentUntouched()
    {
        var files = new FakeFileSystem()
            .AddFile($@"{Logs}\app-20200101.log\inner.txt", "inner");

        var deleted = LogRetention.Cleanup(files, Logs, Today, new ListLogger<QaM1LogRetentionTests>());

        Assert.Equal(0, deleted);
        Assert.Empty(files.Log.Removals);
        Assert.True(files.Exists($@"{Logs}\app-20200101.log\inner.txt"));
    }

    [Fact]
    public void Prepare_LogsIsRegularFile_ReturnsNullUnsafeAndNoMutation()
    {
        var world = new StorageWorld().WithPreparedRoot();
        world.Fs.AddFile(Logs, "i am a file");
        var directory = new DiagnosticLogDirectory(() => world.DataDirectory, world.Fs, world.Clock,
            () => new ListLogger<DiagnosticLogDirectory>());

        Assert.Null(directory.Prepare());

        Assert.True(directory.IsFolderUnsafe);
        Assert.DoesNotContain(world.Mutations.All, m => m.Target.StartsWith(Logs, StringComparison.OrdinalIgnoreCase));
        Assert.True(world.Fs.Exists(Logs));
    }

    [Theory]
    [InlineData("app-20200101.log.")]
    [InlineData("app-20200101.log ")]
    [InlineData(" app-20200101.log")]
    [InlineData("app-20200101.log:stream")]
    public void Cleanup_TrailingDotOrSpaceNames_AreNotDeleted(string name)
    {
        var files = new FakeFileSystem();
        try
        {
            files.AddFile($@"{Logs}\{name}", "x");
        }
        catch (Exception)
        {
            return; // the fake refuses such names: nothing to verify
        }

        var deleted = LogRetention.Cleanup(files, Logs, Today, new ListLogger<QaM1LogRetentionTests>());

        // The only file that may ever disappear is a canonical one; here the name is not canonical.
        Assert.Equal(0, deleted);
        Assert.Empty(files.Log.Removals);
    }
}
