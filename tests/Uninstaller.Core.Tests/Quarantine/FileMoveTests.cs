using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Quarantine;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Quarantine.QuarantineWorld;

namespace Uninstaller.Core.Tests.Quarantine;

public sealed class FileMoveTests : IDisposable
{
    private const string App = @"D:\Games\App";
    private const string FilePath = App + @"\cfg.json";
    private readonly QuarantineWorld _world = new();
    private FakeFileSystem Fs => _world.Fs;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<FileMoveResult> Move(string path = FilePath, QuarantineItemKind kind = QuarantineItemKind.File, long size = 1) =>
        _world.CreateStore().OpenSession(Info()).MoveAsync(path, kind, size, Ct);

    private async Task<IReadOnlyList<QuarantineItem>> Items() =>
        (await _world.CreateStore().EnumerateAsync(Ct)).Single().Parts.Single().Items;

    public void Dispose()
    {
        Assert.Empty(_world.Mutations.HardDeletions);
        Assert.DoesNotContain(_world.Mutations.All, m => m.Kind == MutationKind.WriteFileAtomic
            && m.Target != DRoot + @"\.uninstaller-quarantine");
    }

    [Fact]
    public async Task File_FlushedPlanBeforeMove_ThenOutcome()
    {
        const FileAttributes attributes = FileAttributes.Hidden | FileAttributes.ReadOnly;
        Fs.AddSizedFile(FilePath, 5120);
        Fs.SetAttributes(FilePath, attributes);
        var result = await Move(size: 5120);
        Assert.Equal(FileMoveStatus.Moved, result.Status);
        Assert.False(Fs.Exists(FilePath));
        var handle = Assert.Single(result.Moved);
        var item = Assert.Single(await Items());
        Assert.Equal(result.OperationId, item.OperationId);
        Assert.Equal(5120, item.SizeBytes);
        Assert.Equal(attributes, item.Attributes);
        Assert.Equal(QuarantineItemState.InQuarantine, item.State);
        var writes = _world.Mutations.All.Where(m => m.Kind == MutationKind.Move ||
            (m.Kind == MutationKind.FlushToDisk && m.Target == handle.ManifestPath)).Select(m => m.Kind);
        Assert.Equal([MutationKind.FlushToDisk, MutationKind.FlushToDisk, MutationKind.Move, MutationKind.FlushToDisk], writes);
    }

    [Fact]
    public async Task Directory_OneRenameOnItsOwnVolume()
    {
        Fs.AddFile(App + @"\a\b\c\file", "x");
        var result = await Move(App, QuarantineItemKind.Directory);
        var slot = Assert.Single(result.Moved).SlotPath!;
        Assert.StartsWith(DRoot + "\\", slot, StringComparison.Ordinal);
        Assert.True(Fs.Exists(slot + @"\a\b\c\file"));
        Assert.False(Fs.Exists(CRoot));
        Assert.Single(await Items());
        Assert.Equal(0, Fs.CallCount(FakeFileSystemOperation.ListQuarantineSource));
    }

    [Theory]
    [InlineData(IoErrorKind.CrossVolume)]
    [InlineData(IoErrorKind.NotFound)]
    public async Task RenameRefused_NoFallback(IoErrorKind error)
    {
        Fs.AddFile(FilePath);
        Fs.InjectFault(FakeFileSystemOperation.Move, App, error);
        var result = await Move(App, QuarantineItemKind.Directory);
        Assert.Equal(FileMoveStatus.Failed, result.Status);
        Assert.Equal(error, Assert.Single(result.Remaining).Reason);
        Assert.True(Fs.Exists(FilePath));
        Assert.Single(_world.Mutations.Removals);
    }

    [Fact]
    public async Task NestedBusyFile_RetryDeepestFirst_OnlyFreeFileMoved()
    {
        const string sub = App + @"\sub";
        Fs.AddFile(sub + @"\x").MarkBusy(sub + @"\x").AddFile(sub + @"\y", "xy");
        var result = await Move(App, QuarantineItemKind.Directory, 2);
        Assert.Equal(FileMoveStatus.Partial, result.Status);
        Assert.Contains(new FileMoveIssue(sub + @"\x", IoErrorKind.Busy), result.Remaining);
        Assert.Equal(2, result.MovedBytes);
        Assert.True(Fs.Exists(sub + @"\x"));
        Assert.False(Fs.Exists(sub + @"\y"));
        Assert.Equal([sub, App], _world.Mutations.Removals.TakeLast(2).Select(m => m.Target));
    }

    [Fact]
    public async Task RetrySuccess_CoversFailedChildren_NoDoubleCounting()
    {
        Fs.AddFile(FilePath, "x").AddFile(App + @"\y", "yy");
        Fs.InjectFault(FakeFileSystemOperation.Move, App, IoErrorKind.Busy);
        Fs.InjectFault(FakeFileSystemOperation.Move, FilePath, IoErrorKind.AccessDenied);
        var result = await Move(App, QuarantineItemKind.Directory, 3);
        Assert.Empty(result.Remaining);
        Assert.Equal(3, result.MovedBytes);
        Assert.Equal(1, (await Items()).Last().SizeBytes);
        Assert.True(Fs.Exists(result.Moved.Last().SlotPath + @"\cfg.json"));
    }

    [Fact]
    public async Task CancellationDuringFallback_FinishesAndRetriesBusyParent()
    {
        Fs.AddDirectory(App).MarkBusy(App);
        for (var i = 0; i < 5; i++)
        {
            Fs.AddFile(App + "\\" + i, "x");
        }

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Fs.OnOperation = (op, path) =>
        {
            if (op == FakeFileSystemOperation.Move && path == App + @"\2")
            {
                cancel.Cancel();
            }
        };
        var result = await _world.CreateStore().OpenSession(Info()).MoveAsync(App, QuarantineItemKind.Directory, 5, cancel.Token);
        Assert.True(cancel.IsCancellationRequested);
        Assert.Equal(5, result.Moved.Count);
        Assert.Equal(new FileMoveIssue(App, IoErrorKind.Busy), Assert.Single(result.Remaining));
        Assert.Equal(2, _world.Mutations.Removals.Count(m => m.Target == App));
    }

    [Theory]
    [InlineData(true, IoErrorKind.AccessDenied)]
    [InlineData(false, IoErrorKind.NotFound)]
    public async Task DeniedOrMissing_ClosesPlan(bool exists, IoErrorKind error)
    {
        if (exists)
        {
            Fs.AddFile(FilePath).DenyAccess(FilePath);
        }

        var result = await Move();
        Assert.Equal(error, Assert.Single(result.Remaining).Reason);
        var item = Assert.Single(await Items());
        Assert.Equal(QuarantineItemState.Failed, item.State);
        Assert.Equal(error.ToString(), item.ReasonCode);
        Assert.Equal(exists, Fs.Exists(FilePath));
    }

    [Theory]
    [InlineData(@"E:\App")]
    [InlineData(@"Z:\App")]
    [InlineData(@"\\srv\share\App")]
    [InlineData(@"X:\App")]
    public async Task Unsupported_NoAccess(string source)
    {
        _world.System.Environment.AddVolume(@"E:\", VolumeKind.Removable).AddVolume(@"Z:\", VolumeKind.Network)
            .AddDriveAlias(@"X:\", @"C:\Windows");
        var recording = new RecordingFileSystem(Fs);
        var result = await _world.CreateStore(recording).OpenSession(Info()).MoveAsync(source, QuarantineItemKind.Directory, 0, Ct);
        Assert.Equal(FileMoveStatus.UnsupportedVolume, result.Status);
        Assert.Empty(recording.Calls);
    }

    [Fact]
    public async Task UnavailableRoot_LeavesSource()
    {
        Fs.AddFile(DRoot).AddFile(FilePath);
        Assert.Equal(QuarantineFailureKind.QuarantineUnavailable, (await Move()).Failure!.Kind);
        Assert.True(Fs.Exists(FilePath));
    }

    [Theory]
    [InlineData(2, 0)]
    [InlineData(4, 1)]
    [InlineData(5, 2)]
    public async Task ManifestFault_AbortsFallbackAndRetries(int failAt, int attempts)
    {
        Fs.AddFile(FilePath).AddFile(App + @"\z").MarkBusy(App);
        var count = 0;
        Fs.OnOperation = (op, path) =>
        {
            if (op == FakeFileSystemOperation.AppendLine && ++count == failAt)
            {
                Fs.InjectFault(op, path, IoErrorKind.DiskFull);
            }
        };
        var result = await Move(App, QuarantineItemKind.Directory);
        Assert.True(result.StopOperation);
        Assert.Equal(IoErrorKind.DiskFull, result.Failure!.IoError);
        Assert.Equal(attempts, _world.Mutations.Removals.Count);
        Assert.Equal(failAt, count);
        Assert.True(Fs.Exists(App + @"\z"));
        Assert.Equal(attempts == 2 ? 1 : 0, result.Moved.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CrashAroundRename_ReconcilesLiteralTwin(bool renamed)
    {
        var path = FilePath + ".";
        Fs.AddFile(FilePath, "keep").AddFile(path, "move");
        var session = _world.CreateStore().OpenSession(Info());
        var item = session.Plan(QuarantineWorld.File(path)).Item!;
        if (renamed)
        {
            Fs.MoveToQuarantine(path, item.SlotPath!, 0);
        }

        var report = await _world.CreateStore().ReconcileAsync();
        Assert.Equal(renamed ? 1 : 0, report.Moved);
        Assert.Equal(renamed ? 0 : 1, report.NotMoved);
        Assert.Equal("keep"u8.ToArray(), Fs.ReadAllBytes(FilePath));
    }

    [Fact]
    public async Task ExistingLinkAncestor_UnsupportedBeforeCreatingRoot()
    {
        Fs.AddJunction(App, @"C:\Windows");
        var result = await Move();
        Assert.Equal(FileMoveStatus.UnsupportedVolume, result.Status);
        Assert.True(_world.Mutations.IsEmpty);
    }

    [Theory]
    [InlineData(false, FakeFileSystemOperation.Move)]
    [InlineData(true, FakeFileSystemOperation.Move)]
    [InlineData(true, FakeFileSystemOperation.GetQuarantineSource)]
    public async Task ReplacementTree_NeverRenamedByLeafOrParent(bool nested, FakeFileSystemOperation when)
    {
        Fs.AddFile(FilePath);
        if (nested)
        {
            Fs.InjectFault(FakeFileSystemOperation.Move, App, IoErrorKind.Busy);
        }

        var foreign = FilePath + @"\foreign";
        Fs.OnOperation = (op, path) =>
        {
            if (op == when && path == FilePath)
            {
                Fs.ReplaceFileWithDirectory(path).AddFile(foreign, "keep");
            }
        };

        var result = nested ? await Move(App, QuarantineItemKind.Directory) : await Move();
        Assert.Equal(FileMoveStatus.Failed, result.Status);
        Assert.Contains(new FileMoveIssue(FilePath, IoErrorKind.WrongEntryType), result.Remaining);
        Assert.True(Fs.Exists(foreign));
        Assert.DoesNotContain(_world.Mutations.Removals, m => m.Failure is null);
        var items = await Items();
        Assert.All(items, item => Assert.Equal(QuarantineItemState.Failed, item.State));
        Assert.Equal(nameof(IoErrorKind.WrongEntryType), Assert.Single(items, i => i.Source == FilePath).ReasonCode);
    }

    [Fact]
    public async Task FileReplacedByTree_NoRenameOrDescent()
    {
        Fs.AddFile(FilePath + @"\foreign");
        var result = await Move();
        Assert.Equal(IoErrorKind.WrongEntryType, Assert.Single(result.Remaining).Reason);
        Assert.Empty(_world.Mutations.Removals);
        Assert.Equal(0, Fs.CallCount(FakeFileSystemOperation.ListQuarantineSource));
    }

    [Fact]
    public async Task ParentReplacedBeforeRename_NoTraversal()
    {
        Fs.AddFile(FilePath).AddFile(@"C:\Windows\cfg.json", "keep");
        Fs.OnOperation = (op, path) =>
        {
            if (op == FakeFileSystemOperation.Move && path == FilePath)
            {
                Fs.ReplaceWithJunction(App, @"C:\Windows");
            }
        };
        var result = await Move();
        Assert.Equal(IoErrorKind.LinkInPath, Assert.Single(result.Remaining).Reason);
        Assert.True(Fs.Exists(@"C:\Windows\cfg.json"));
    }
}
