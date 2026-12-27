using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Tests.Quarantine;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Removal.RestoreFixture;

namespace Uninstaller.Core.Tests.Removal;

public sealed class RestoreExecutorTests
{
    [Fact]
    public async Task MixedRecord_RestoresInOrderAndAuditsEachItem()
    {
        var f = new RestoreFixture();
        f.Reg();
        var file = f.File();
        var folder = f.File(Folder, QuarantineItemKind.Directory);
        var summary = await f.Restore();

        Assert.Equal(3, summary.Counts[RestoreStatus.Restored]);
        Assert.Equal([folder.Number, file.Number, 1], summary.Items.Select(i => i.Id.Number));
        Assert.Equal("old"u8.ToArray(), f.Fs.ReadAllBytes(Config));
        Assert.True(f.Fs.GetEntry(Folder)!.Attributes.HasFlag(FileAttributes.Hidden));
        Assert.False(f.Fs.Exists(file.SlotPath!));
        Assert.False(f.Fs.Exists(folder.SlotPath!));
        Assert.Equal(Value.Value, f.Registry.GetValueBytes(Cu, View, Key, "v"));
        Assert.All(await f.Items(), i => Assert.Equal(QuarantineItemState.Restored, i.State));
        Assert.Equal(3, f.World.Journal.Entries.Count(e => e.Kind == JournalActionKind.Restored && e.Result == JournalResult.Ok));
    }

    [Fact]
    public async Task KeysRemovedChildFirst_RestoredParentFirst_NoSelfMadeConflict()
    {
        var f = new RestoreFixture();
        var main = f.Reg(Key + @"\Window\Main");
        var window = f.Reg(Key + @"\Window");
        var root = f.Reg(Key);
        var summary = await f.Restore();

        Assert.Equal([root.Number, window.Number, main.Number], summary.Items.Select(i => i.Id.Number));
        Assert.All(summary.Items, i => Assert.Equal(RestoreStatus.Restored, i.Outcome.Status));
        Assert.All(await f.Items(), i => Assert.Equal(QuarantineItemState.Restored, i.State));
    }

    [Fact]
    public async Task ParentKeyTakenByForeignData_StaysConflictAndUntouched()
    {
        var f = new RestoreFixture();
        var child = f.Reg(Key + @"\Window");
        var root = f.Reg(Key);
        f.Registry.AddValue(Cu, View, Key, "v", RegistryValue.String("foreign"));
        var summary = await f.Restore();

        Assert.Equal(new RestoreOutcome(RestoreStatus.Conflict, "KeyExists"),
            summary.Items.Single(i => i.Id.Number == root.Number).Outcome);
        Assert.Equal(RestoreStatus.Restored, summary.Items.Single(i => i.Id.Number == child.Number).Outcome.Status);
        Assert.Equal(RegistryValue.String("foreign"), f.Registry.GetValue(Cu, View, Key, "v"));
        Assert.Equal(QuarantineItemState.InQuarantine, (await f.Items()).Single(i => i.Number == root.Number).State);
    }

    [Fact]
    public async Task SelectOneFolder_EqualNumbersOnDifferentVolumesAreDistinct()
    {
        var f = new RestoreFixture();
        var file = f.File(@"D:\Vendor\File");
        var folder = f.File(Folder, QuarantineItemKind.Directory);
        var reg = f.Reg();
        Assert.Equal(file.Number, folder.Number);
        var id = new RestoreId(folder.ManifestPath, folder.Number);
        var result = await f.Restore(FileConflictPolicy.Skip, id, id);
        Assert.Equal(id, Assert.Single(result.Items).Id);
        Assert.True(f.Fs.Exists(Folder));
        Assert.True(f.Fs.Exists(file.SlotPath!));
        Assert.True(f.Fs.Exists(reg.SlotPath!));
        Assert.Equal(2, (await f.Items()).Count(i => i.State == QuarantineItemState.InQuarantine));
    }

    [Theory]
    [InlineData("Untrusted")]
    [InlineData("NoHeader")]
    [InlineData("IncompatibleVersion")]
    public async Task CannotTrustAnyPart_RejectWholeRecord(string reason)
    {
        var f = new RestoreFixture();
        var file = f.File();
        f.Reg();
        var w = f.World.WithRoot(QuarantineWorld.DRoot);
        w.AddRecord(QuarantineWorld.DRoot, f.Id, reason switch
        {
            "Untrusted" => [w.Header(f.Id), ManifestCodec.EncodeUntrusted(w.Clock.GetUtcNow(), QuarantineWorld.DRoot)],
            "NoHeader" => ["{}"],
            _ => [w.Header(f.Id, 999)],
        });
        var result = await f.Restore();
        Assert.Equal(reason, result.RecordError);
        Assert.Equal(2, result.Counts[RestoreStatus.Unavailable]);
        Assert.True(f.Fs.Exists(file.SlotPath!));
        Assert.False(f.Registry.KeyExists(Cu, View, Key));
    }

    [Fact]
    public async Task UnsupportedAndUnavailable_AreAuditedAndDoNotPreventOtherRestores()
    {
        var f = new RestoreFixture();
        var file = f.File();
        var w = f.World;
        var lines = new List<string>();
        foreach (var state in new[] { QuarantineOutcome.PendingReboot, QuarantineOutcome.Failed, QuarantineOutcome.DeletedPermanently,
            QuarantineOutcome.Restored, QuarantineOutcome.Purged, QuarantineOutcome.Moved })
        {
            var n = lines.Count + 2;
            lines.Add(w.Planned(n, "service", kind: QuarantineItemKind.Service, slot: null));
            lines.Add(w.Outcome(n, state));
        }

        foreach (var line in lines)
        {
            f.Fs.AppendLine(file.ManifestPath, line);
        }

        var summary = await f.Restore();
        Assert.Equal(5, summary.Counts[RestoreStatus.Unavailable]);
        Assert.Equal(1, summary.Counts[RestoreStatus.Unsupported]);
        Assert.Equal(1, summary.Counts[RestoreStatus.Restored]);
        Assert.Equal(7, w.Journal.Entries.Count(e => e.Kind == JournalActionKind.Restored));
    }

    private sealed class Additional : IRemovalHandler, IRestoreHandler
    {
        public RestoreAction? Action { get; private set; }
        public bool CanHandle(FindingTarget target) => false;
        public Task<RemovalOutcome> RemoveAsync(RemovalAction action, QuarantineSession session) => throw new NotSupportedException();
        public bool CanRestore(QuarantineItem item) => item.Kind == QuarantineItemKind.Service;
        public int RestoreOrder(QuarantineItem item) => 60;
        public Task<RestoreOutcome> RestoreAsync(RestoreAction action)
        {
            Action = action;
            return Task.FromResult(new RestoreOutcome(RestoreStatus.Restored));
        }
    }

    [Fact]
    public async Task AdditionalHandler_ReceivesItemAndPolicy()
    {
        var f = new RestoreFixture();
        var handle = f.Session.Plan(new(QuarantineItemKind.Service, "service", QuarantineSlotKind.Services, 0)).Item!;
        Assert.Null(f.Session.Complete(handle, QuarantineOutcome.Moved));
        var handler = new Additional();
        using var executor = f.Executor(null, null, handler);
        await executor.RestoreAsync(new(f.Id, Policy: FileConflictPolicy.KeepBoth), cancellationToken: Ct);
        Assert.Equal("service", handler.Action!.Item.Source);
        Assert.Equal(FileConflictPolicy.KeepBoth, handler.Action.Policy);
    }

    private sealed class CancelAfterTwo(CancellationTokenSource source) : IProgress<RestoreProgress>
    {
        public void Report(RestoreProgress value)
        {
            Assert.Equal(5, value.Total);
            if (value.Completed == 2)
            {
                source.Cancel();
            }
        }
    }

    [Fact]
    public async Task Cancellation_OnlyCompletedItemsAreJournalled()
    {
        var f = new RestoreFixture();
        for (var i = 0; i < 5; i++)
        {
            f.File(Config + i);
        }

        using var source = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        using var executor = f.Executor();
        var summary = await executor.RestoreAsync(new(f.Id), new CancelAfterTwo(source), source.Token);
        Assert.True(summary.Cancelled);
        Assert.Equal(2, summary.Counts[RestoreStatus.Restored]);
        Assert.Equal(3, (await f.Items()).Count(i => i.State == QuarantineItemState.InQuarantine));
        Assert.Equal(2, f.World.Journal.Entries.Count(e => e.Kind == JournalActionKind.Restored));
    }

    [Fact]
    public async Task FailedManifestWrite_ReconcileAfterRestartThenRejectRepeat()
    {
        var f = new RestoreFixture();
        var slot = f.File();
        f.Fs.InjectFault(FakeFileSystemOperation.AppendLine, slot.ManifestPath, IoErrorKind.DiskFull);
        Assert.Equal(RestoreStatus.Restored, (await f.Restore()).Items.Single().Outcome.Status);
        Assert.Equal(QuarantineItemState.InQuarantine, (await f.Items()).Single().State);
        var fresh = f.World.CreateStore();
        using var executor = f.Executor(fresh);
        var result = await executor.RestoreAsync(new(f.Id), cancellationToken: Ct);
        Assert.Equal(RestoreStatus.Unavailable, Assert.Single(result.Items).Outcome.Status);
        var item = Assert.Single(await f.Items());
        Assert.Equal(QuarantineItemState.Restored, item.State);
        Assert.Equal("ReconciledRestore", item.ReasonCode);
        Assert.Null(item.ActualPath); // not confirmed by reconciliation (review R1-4)
        Assert.Contains(f.World.Journal.Entries, e => e.Kind == JournalActionKind.QuarantineReconciled);
    }
}
