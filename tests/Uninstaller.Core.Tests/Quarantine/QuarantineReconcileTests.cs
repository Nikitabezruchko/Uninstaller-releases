using NSubstitute;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Quarantine;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Quarantine.QuarantineWorld;

namespace Uninstaller.Core.Tests.Quarantine;

/// <summary>F-038 FR-16–FR-19: the startup reconciliation of interrupted items. Checks only; never moves or deletes.</summary>
public sealed class QuarantineReconcileTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CrashAfterRename_Moved_InQuarantine_Journaled_AC20()
    {
        var world = new QuarantineWorld();
        world.Fs.AddFile(@"D:\Games\Vendor\a.txt", "a");
        var item = world.CreateStore().OpenSession(Info()).Plan(File(@"D:\Games\Vendor\a.txt")).Item!;
        world.Fs.Move(@"D:\Games\Vendor\a.txt", item.SlotPath!); // the executor's rename, then a crash before Complete

        var store = world.CreateStore();
        var report = await store.ReconcileAsync();
        var state = (await store.EnumerateAsync(Ct)).Single().Parts.Single().Items.Single().State;

        Assert.Equal(QuarantineItemState.InQuarantine, state);
        Assert.Equal(new QuarantineReconcileReport(1, 1, 0, 0, 0, 0), report);
        var entry = Assert.Single(world.Journal.Entries, e => e.Kind == JournalActionKind.QuarantineReconciled);
        Assert.Equal("Moved", entry.Data["outcome"]);
        Assert.Equal(@"D:\Games\Vendor\a.txt", entry.Target!.Path);
        Assert.Equal("Vendor App", entry.Program!.Name);
    }

    [Fact]
    public async Task CrashBeforeRename_FailedNotMoved_SourceUntouched_Journaled_AC21()
    {
        var world = new QuarantineWorld();
        world.Fs.AddFile(@"D:\Games\Vendor\a.txt", "a");
        world.CreateStore().OpenSession(Info()).Plan(File(@"D:\Games\Vendor\a.txt"));
        var before = world.Mutations.All.Count;

        var store = world.CreateStore();
        var report = await store.ReconcileAsync();
        var item = (await store.EnumerateAsync(Ct)).Single().Parts.Single().Items.Single();

        Assert.Equal((QuarantineItemState.Failed, QuarantineReasons.InterruptedNotMoved), (item.State, item.ReasonCode));
        Assert.Equal(1, report.NotMoved);
        Assert.Equal("a", System.Text.Encoding.UTF8.GetString(world.Fs.ReadAllBytes(@"D:\Games\Vendor\a.txt")));
        Assert.DoesNotContain(world.Mutations.All.Skip(before), m => m.Kind is not (MutationKind.AppendLine or MutationKind.FlushToDisk));
        Assert.Contains(world.Journal.Entries, e => e.Kind == JournalActionKind.QuarantineReconciled && e.Data["reason"] == QuarantineReasons.InterruptedNotMoved);
    }

    [Fact]
    public async Task NowhereToBeFound_FailedNotFound_NothingCreated_AC22()
    {
        var world = new QuarantineWorld();
        world.CreateStore().OpenSession(Info()).Plan(File(@"D:\Games\Vendor\gone.txt"));
        var before = world.Mutations.All.Count;

        var store = world.CreateStore();
        await store.ReconcileAsync();
        var item = (await store.EnumerateAsync(Ct)).Single().Parts.Single().Items.Single();

        Assert.Equal((QuarantineItemState.Failed, QuarantineReasons.InterruptedNotFound), (item.State, item.ReasonCode));
        Assert.False(world.Fs.Exists(@"D:\Games\Vendor\gone.txt"));
        Assert.DoesNotContain(world.Mutations.All.Skip(before), m => m.Kind is not (MutationKind.AppendLine or MutationKind.FlushToDisk));
    }

    [Fact]
    public async Task ServiceWithoutRule_ManifestUnchanged_Incomplete_Warning_AC23()
    {
        var world = new QuarantineWorld();
        world.CreateStore().OpenSession(Info()).Plan(new QuarantinePlanRequest(QuarantineItemKind.Service, "VendorSvc", QuarantineSlotKind.Services, 0));
        var manifest = world.Mutations.All.Last(m => m.Kind == MutationKind.AppendLine).Target;
        var bytes = world.Fs.ReadAllBytes(manifest);

        var store = world.CreateStore();
        var report = await store.ReconcileAsync();
        var item = (await store.EnumerateAsync(Ct)).Single().Parts.Single().Items.Single();

        Assert.Equal(bytes, world.Fs.ReadAllBytes(manifest));
        Assert.Equal(QuarantineItemState.Incomplete, item.State);
        Assert.Equal(1, report.NoRule);
        Assert.Contains(world.Log.Warnings, w => w.Message.Contains("no reconciliation rule", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NewerSchema_Listed_Incompatible_ManifestByteForByteUnchanged_AC19()
    {
        var world = new QuarantineWorld().WithRoot(CRoot);
        var op = world.NewOperationId();
        var manifest = world.AddRecord(CRoot, op, [world.Header(op, version: 2), world.Planned(1, @"C:\a.txt")]);
        var bytes = world.Fs.ReadAllBytes(manifest);
        var store = world.CreateStore();

        var record = (await store.EnumerateAsync(Ct)).Single();
        var report = await store.ReconcileAsync();
        var appended = await store.AppendAsync(
            new QuarantineItem(op, 1, manifest, CRoot, QuarantineItemKind.File, "File", @"C:\a.txt", null, null, 0, 0, null,
                new Dictionary<string, string>(), QuarantineItemState.Incomplete, null),
            QuarantineOutcome.Purged,
            null,
            Ct);

        Assert.True(record.Flags.HasFlag(QuarantineRecordFlags.IncompatibleVersion));
        Assert.Equal(0, report.Checked);
        Assert.Equal(QuarantineFailureKind.NotAppendable, appended!.Kind);
        Assert.Equal(bytes, world.Fs.ReadAllBytes(manifest));
    }

    [Fact]
    public async Task RootNotProtectedAsIs_NotReconciled_NothingChanged()
    {
        var world = new QuarantineWorld();
        world.Fs.AddDirectory(CRoot);
        var op = world.NewOperationId();
        var manifest = world.AddRecord(CRoot, op, [world.Header(op), world.Planned(1, @"C:\a.txt")]);
        var bytes = world.Fs.ReadAllBytes(manifest);

        var report = await world.CreateStore().ReconcileAsync();

        Assert.Equal(1, report.SkippedRecords);
        Assert.Equal(bytes, world.Fs.ReadAllBytes(manifest));
        Assert.True(world.Mutations.IsEmpty);
    }

    [Fact]
    public async Task ReconcileAsync_OnceAndNeverFaults()
    {
        var world = new QuarantineWorld();
        world.Settings.Current.Returns(_ => throw new InvalidOperationException("not loaded"));
        var store = world.CreateStore();

        var first = store.ReconcileAsync();
        var second = store.ReconcileAsync();

        Assert.Same(first, second);
        Assert.Equal(QuarantineReconcileReport.Empty, await first);
    }

    [Fact]
    public async Task OperationOfThisRun_NotReconciled_ItsManifestUnchanged_S1_1()
    {
        var world = new QuarantineWorld();
        world.Fs.AddFile(@"D:\Games\Vendor\a.txt", "a");
        var store = world.CreateStore();
        var session = store.OpenSession(Info());
        var item = session.Plan(File(@"D:\Games\Vendor\a.txt")).Item!;
        var manifest = world.Lines(item.ManifestPath);

        // The executor has not moved the file yet; the reconciliation of the same run must not decide "not moved" for it.
        var report = await store.ReconcileAsync();
        world.Fs.Move(@"D:\Games\Vendor\a.txt", item.SlotPath!);
        Assert.Null(session.Complete(item, QuarantineOutcome.Moved));
        var state = (await store.EnumerateAsync(Ct)).Single().Parts.Single().Items.Single().State;

        Assert.Equal(0, report.Checked);
        Assert.Equal(manifest.Length + 1, world.Lines(item.ManifestPath).Length);
        Assert.Equal(QuarantineItemState.InQuarantine, state);
        Assert.DoesNotContain(world.Journal.Entries, e => e.Kind == JournalActionKind.QuarantineReconciled);
    }

    [Theory]
    [InlineData(@"..\..\x", @"D:\Games\a.txt")]
    [InlineData(@"C:\Windows\notepad.exe", @"D:\Games\a.txt")]
    [InlineData(@"files\1", @"\\srv\share\a.txt")]
    [InlineData(@"files\1", @"C:\Games\a.txt")]
    public async Task SlotOutsideRecordOrSourceOffVolume_NotChecked_StaysIncomplete_R1_3(string slot, string source)
    {
        var world = new QuarantineWorld().WithRoot(DRoot);
        var op = world.NewOperationId();
        var manifest = world.AddRecord(DRoot, op, [world.Header(op), world.Planned(1, source, slot: slot)]);
        var checkedPaths = new List<string>();
        world.Fs.OnOperation = (operation, path) =>
        {
            if (operation is FakeFileSystemOperation.Exists or FakeFileSystemOperation.GetEntry)
            {
                checkedPaths.Add(path);
            }
        };

        var report = await world.CreateStore().ReconcileAsync();

        Assert.Equal(1, report.NoRule);
        Assert.Equal(2, world.Lines(manifest).Length);
        Assert.DoesNotContain(checkedPaths, p => p.Equals(source, StringComparison.OrdinalIgnoreCase)
                                                 || p.Contains("..", StringComparison.Ordinal)
                                                 || p.StartsWith(@"\\", StringComparison.Ordinal)
                                                 || p.StartsWith(@"C:\Windows", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SlotOutsideRecord_ListedWithoutSlot_Logged_R1_3()
    {
        var world = new QuarantineWorld().WithRoot(DRoot);
        var op = world.NewOperationId();
        world.AddRecord(DRoot, op, [world.Header(op), world.Planned(1, @"D:\Games\a.txt", slot: @"files\..\..\x")]);

        var item = (await world.CreateStore().EnumerateAsync(Ct)).Single().Parts.Single().Items.Single();

        Assert.Null(item.Slot);
        Assert.Contains(world.Log.Warnings, w => w.Message.Contains("slot outside the record layout", StringComparison.Ordinal));
    }
}
