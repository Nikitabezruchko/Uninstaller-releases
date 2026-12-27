using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Settings;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Quarantine.QuarantineWorld;

namespace Uninstaller.Core.Tests.Quarantine;

/// <summary>F-042: the size-limit purge. Fakes only (S-17): nothing is deleted on the real machine.</summary>
public sealed class QuarantineLimitTests
{
    private const long G = 1L << 30;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Spec(int N, long Size, QuarantineOutcome? Outcome = QuarantineOutcome.Moved, bool CreateSlot = true, string? Slot = "auto");

    private sealed record Rec(Guid Op, string Folder, string Manifest)
    {
        public string SlotOf(int n) => $@"{Folder}\files\{n}";
    }

    private static QuarantineWorld World(long limit = 10 * G)
    {
        var world = new QuarantineWorld().WithRoot(CRoot);
        SetLimit(world, limit);
        return world;
    }

    private static void SetLimit(QuarantineWorld world, long limit) =>
        world.Settings.Current.Returns(new AppSettings
        {
            QuarantineFolder = CRoot, PreviousQuarantineFolders = new PathList([]), QuarantineLimitBytes = limit,
        });

    /// <summary>A record started <paramref name="age"/> ago; <paramref name="op"/> overrides the id (equal-time ordering).</summary>
    private static Rec Record(
        QuarantineWorld world, string root, TimeSpan age, Spec[] specs, Guid? op = null, bool untrusted = false, bool damaged = false)
    {
        var started = world.Clock.GetUtcNow() - age;
        var id = op ?? Guid.CreateVersion7(started);
        var lines = new List<string> { ManifestCodec.EncodeHeader(new QuarantineHeader(id, Info(), started, ManifestCodec.SchemaVersion)) };
        foreach (var s in specs)
        {
            lines.Add(world.Planned(s.N, $@"D:\Games\Vendor\f{s.N}.txt", s.Size, slot: s.Slot));
            if (s.Outcome is { } outcome)
            {
                lines.Add(world.Outcome(s.N, outcome));
            }
        }

        if (damaged)
        {
            lines.Insert(1, "this is not json");
        }

        if (untrusted)
        {
            lines.Add(ManifestCodec.EncodeUntrusted(world.Clock.GetUtcNow(), root));
        }

        var manifest = world.AddRecord(root, id, lines);
        var rec = new Rec(id, $@"{root}\{id:D}", manifest);
        foreach (var s in specs.Where(s => s.CreateSlot))
        {
            world.Fs.AddFile(rec.SlotOf(s.N) + @"\data.bin", "x");
        }

        return rec;
    }

    private static Rec Days(QuarantineWorld world, double days, params Spec[] specs) => Record(world, CRoot, TimeSpan.FromDays(days), specs);

    private static bool Gone(QuarantineWorld world, Rec rec, int n = 1) => !world.Fs.Exists(rec.SlotOf(n));

    [Fact]
    public async Task OldestRecordPurgedOnly_OthersUntouched_JournaledWithLimit_AC1()
    {
        var world = World();
        var oldest = Days(world, 40, new Spec(1, 6 * G));
        var middle = Days(world, 20, new Spec(1, 5 * G));
        var young = Days(world, 5, new Spec(1, 3 * G));

        var report = await world.CreateStore().PurgeOverLimitAsync(Ct);

        Assert.True(Gone(world, oldest));
        Assert.False(Gone(world, middle));
        Assert.False(Gone(world, young));
        Assert.True(report.LimitReached);
        Assert.Equal((14 * G, 8 * G, 6 * G), (report.SizeBeforeBytes, report.SizeAfterBytes, report.Purge.FreedBytes));
        var entry = Assert.Single(world.Journal.Entries, e => e.Kind == JournalActionKind.PurgedFromQuarantine);
        Assert.Equal("limit", entry.Data["reason"]);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task SizeEqualToLimitKept_OneByteOverPurgesOldest_AC2(long over, bool purged)
    {
        var world = World();
        var old = Days(world, 40, new Spec(1, 4 * G));
        var recent = Days(world, 5, new Spec(1, 6 * G + over));

        var report = await world.CreateStore().PurgeOverLimitAsync(Ct);

        Assert.Equal(purged, Gone(world, old));
        Assert.True(report.LimitReached);
        Assert.False(Gone(world, recent));
    }

    [Fact]
    public async Task SameHeaderTime_SmallerOperationIdFirst_AC3()
    {
        var world = World(limit: 5 * G);
        var low = Record(world, CRoot, TimeSpan.FromDays(10), [new Spec(1, 4 * G)], op: Guid.Parse("00000000-0000-7000-8000-000000000001"));
        var high = Record(world, CRoot, TimeSpan.FromDays(10), [new Spec(1, 4 * G)], op: Guid.Parse("00000000-0000-7000-8000-000000000002"));

        await world.CreateStore().PurgeOverLimitAsync(Ct);

        Assert.True(Gone(world, low));
        Assert.False(Gone(world, high));
    }

    [Fact]
    public async Task FreshRecord_NotPurged_LimitNotReached_AC4()
    {
        var world = World();
        var fresh = Record(world, CRoot, TimeSpan.FromHours(2), [new Spec(1, 12 * G)]);
        var before = world.Mutations.All.Count;

        var report = await world.CreateStore().PurgeOverLimitAsync(Ct);

        Assert.False(report.LimitReached);
        Assert.Equal(QuarantineLimitBlockers.FreshRecords, report.Blockers);
        Assert.Empty(world.Mutations.All.Skip(before));
        Assert.False(Gone(world, fresh));
    }

    [Fact]
    public async Task FreshnessBoundary_24HoursPurged_JustUnderKept_AC4()
    {
        var world = World(limit: 1);
        var exact = Record(world, CRoot, TimeSpan.FromHours(24), [new Spec(1, 5)]);
        var under = Record(world, CRoot, TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1), [new Spec(1, 5)]);

        await world.CreateStore().PurgeOverLimitAsync(Ct);

        Assert.True(Gone(world, exact));
        Assert.False(Gone(world, under));
    }


    [Fact]
    public async Task PendingRebootItemStays_CountedInSize_LimitNotReached_AC5()
    {
        var world = World();
        var rec = Days(world, 40, new Spec(1, 2 * G, QuarantineOutcome.PendingReboot), new Spec(2, 3 * G));
        Record(world, CRoot, TimeSpan.FromHours(2), [new Spec(1, 9 * G)]);

        var report = await world.CreateStore().PurgeOverLimitAsync(Ct);

        Assert.Equal(3 * G, report.Purge.FreedBytes);
        Assert.True(Gone(world, rec, 2));
        Assert.False(Gone(world, rec, 1));
        Assert.True(world.Fs.Exists(rec.Manifest));
        Assert.Equal(11 * G, report.SizeAfterBytes);
        Assert.False(report.LimitReached);
        Assert.Equal(QuarantineLimitBlockers.FreshRecords | QuarantineLimitBlockers.SkippedItems, report.Blockers);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UntrustedOrDamagedRecordOverLimit_TrustedUntouched_LimitNotReached_AC6(bool damaged)
    {
        var world = World();
        var bad = Record(world, CRoot, TimeSpan.FromDays(60), [new Spec(1, 8 * G)], untrusted: !damaged, damaged: damaged);
        var trusted = Days(world, 40, new Spec(1, 3 * G));
        var before = world.Mutations.All.Count;

        var report = await world.CreateStore().PurgeOverLimitAsync(Ct);

        Assert.Equal(11 * G, report.SizeBeforeBytes); // counted in the report ...
        Assert.Empty(world.Mutations.All.Skip(before)); // ... but only the trusted 3 GB decide: nothing is purged
        Assert.False(Gone(world, bad));
        Assert.False(Gone(world, trusted));
        Assert.False(report.LimitReached);
        Assert.Equal(QuarantineLimitBlockers.UntrustedRecords, report.Blockers);
    }

    [Fact]
    public async Task HugeSizeInUntrustedRootRecord_TrustedRecordsNeverPurgedForIt_S1_1()
    {
        var world = new QuarantineWorld().WithRoot(CRoot);
        world.Fs.AddDirectory(DRoot); // a root created by a user: not protected, not trusted as is
        SetLimit(world, 10 * G);
        var planted = Guid.CreateVersion7();
        world.AddRecord(DRoot, planted,
        [
            ManifestCodec.EncodeHeader(new QuarantineHeader(planted, Info(), world.Clock.GetUtcNow() - TimeSpan.FromDays(60), ManifestCodec.SchemaVersion)),
            world.Planned(1, @"D:\x.bin", 1L << 50),
            world.Outcome(1, QuarantineOutcome.Moved),
        ]);
        var trusted = Days(world, 40, new Spec(1, 3 * G));
        var before = world.Mutations.All.Count;

        var report = await world.CreateStore().PurgeOverLimitAsync(Ct);

        Assert.Empty(world.Mutations.All.Skip(before));
        Assert.False(Gone(world, trusted));
        Assert.False(report.LimitReached);
        Assert.True((report.Blockers & QuarantineLimitBlockers.UntrustedRecords) != 0);
    }

    [Fact]
    public async Task NegativeSize_CountsAsZero_NoExtraRecordPurged_S1_1()
    {
        var world = World(limit: 5 * G);
        var negative = Days(world, 40, new Spec(1, -100 * G));
        var next = Days(world, 20, new Spec(1, 4 * G));
        var other = Days(world, 10, new Spec(1, 4 * G));

        var report = await world.CreateStore().PurgeOverLimitAsync(Ct);

        // 8 GB in total (not -92): the oldest record (0) goes, then the next 4 GB; the freed size is never negative.
        Assert.True(Gone(world, negative));
        Assert.True(Gone(world, next));
        Assert.False(Gone(world, other));
        Assert.Equal(4 * G, report.Purge.FreedBytes);
        Assert.True(report.LimitReached);
    }

    [Theory]
    [InlineData("noheader")]
    [InlineData("incompatible")]
    public async Task NoHeaderOrIncompatibleRecord_NothingDeleted_AC9(string kind)
    {
        var world = World();
        var id = Guid.CreateVersion7();
        var started = world.Clock.GetUtcNow() - TimeSpan.FromDays(60);
        var lines = new List<string>();
        if (kind == "incompatible")
        {
            lines.Add(ManifestCodec.EncodeHeader(new QuarantineHeader(id, Info(), started, 2)));
        }

        lines.Add(world.Planned(1, @"D:\x.bin", 12 * G));
        lines.Add(world.Outcome(1, QuarantineOutcome.Moved));
        var manifest = world.AddRecord(CRoot, id, lines);
        world.Fs.AddFile($@"{CRoot}\{id:D}\files\1\data.bin", "x");
        var before = world.Mutations.All.Count;

        var report = await world.CreateStore().PurgeOverLimitAsync(Ct);

        Assert.Empty(world.Mutations.All.Skip(before));
        Assert.True(world.Fs.Exists(manifest));
        Assert.Equal(0, report.Purge.ItemsPurged);
    }

    [Fact]
    public async Task AbsoluteSlotPath_Corrupt_NothingDeleted_AC9()
    {
        var world = World();
        Days(world, 40, new Spec(1, 12 * G, CreateSlot: false, Slot: @"C:\Windows\System32"));
        world.Fs.AddFile(@"C:\Windows\System32\keep.dll", "k");
        var before = world.Mutations.All.Count;

        var report = await world.CreateStore().PurgeOverLimitAsync(Ct);

        Assert.Empty(world.Mutations.All.Skip(before));
        Assert.Equal(1, report.Purge.Errors);
        Assert.True(world.Fs.Exists(@"C:\Windows\System32\keep.dll"));
    }

    [Fact]
    public async Task SlotFolderIsAJunction_NothingDeleted_AC9()
    {
        var world = World();
        var rec = Days(world, 40, new Spec(1, 12 * G, CreateSlot: false));
        world.Fs.AddFile(@"C:\Windows\System32\1\victim.dll", "v");
        world.Fs.AddJunction(rec.Folder + @"\files", @"C:\Windows\System32");
        var before = world.Mutations.All.Count;

        var report = await world.CreateStore().PurgeOverLimitAsync(Ct);

        Assert.Empty(world.Mutations.All.Skip(before));
        Assert.True(world.Fs.Exists(@"C:\Windows\System32\1\victim.dll"));
        Assert.False(report.LimitReached);
    }

    [Fact]
    public async Task SymlinkToFileInSlot_LinkRemoved_TargetKept_AC9()
    {
        var world = World();
        var rec = Days(world, 40, new Spec(1, 12 * G));
        world.Fs.AddFile(@"C:\Users\u\secret.txt", "s");
        world.Fs.AddSymbolicLink(rec.SlotOf(1) + @"\sym", @"C:\Users\u\secret.txt", isDirectory: false);
        world.Fs.InjectFault(FakeFileSystemOperation.ReadAllBytes, rec.SlotOf(1) + @"\sym", IoErrorKind.Other, times: 10);

        var report = await world.CreateStore().PurgeOverLimitAsync(Ct);

        Assert.Equal(1, report.Purge.ItemsPurged);
        Assert.True(world.Fs.Exists(@"C:\Users\u\secret.txt"));
    }

    [Fact]
    public async Task OperationBeingRestored_Skipped_NextRunPurges_AC9()
    {
        var world = World(limit: 5 * G);
        var restoring = Days(world, 40, new Spec(1, 12 * G));
        var store = world.CreateStore();

        using (await store.BeginRestoreAsync(restoring.Op, Ct))
        {
            var report = await store.PurgeOverLimitAsync(Ct);
            Assert.Equal(0, report.Purge.ItemsPurged);
            Assert.Equal(QuarantineLimitBlockers.UntrustedRecords, report.Blockers);
        }

        Assert.False(Gone(world, restoring));
        Assert.Equal(1, (await store.PurgeOverLimitAsync(Ct)).Purge.ItemsPurged);
    }

    private sealed class BlockingRule(ManualResetEventSlim gate) : IQuarantineReconcileRule
    {
        public bool AppliesTo(QuarantineItem item) => true;

        public (QuarantineOutcome Outcome, string? ReasonCode)? Reconcile(QuarantineItem item, IFileSystem files)
        {
            gate.Wait();
            return null;
        }
    }

    [Fact]
    public async Task BeforeReconcileFinishes_NothingPurged_SecondCallNotRun_Cancel_AC10()
    {
        var world = World(limit: 5 * G);
        using var gate = new ManualResetEventSlim(false);
        world.Rules.Add(new BlockingRule(gate));
        var old = Days(world, 40, new Spec(1, 12 * G), new Spec(2, 1, Outcome: null)); // an unfinished item keeps the reconciliation busy
        var store = world.CreateStore();
        using var cts = new CancellationTokenSource();
        try
        {
            var first = store.PurgeOverLimitAsync(cts.Token);
            await Task.Delay(150, Ct);
            Assert.False(first.IsCompleted);
            Assert.False(Gone(world, old));
            Assert.False((await store.PurgeOverLimitAsync(Ct)).Ran); // one run at a time

            await cts.CancelAsync();
            var cancelled = await first;
            Assert.True(cancelled.Purge.Cancelled);
            Assert.True((cancelled.Blockers & QuarantineLimitBlockers.Errors) != 0);
            Assert.False(Gone(world, old));
        }
        finally
        {
            gate.Set();
        }

        var after = await store.PurgeOverLimitAsync(Ct); // the reconciliation is done now
        Assert.True(Gone(world, old));
        Assert.True(after.LimitReached);
    }
    [Fact]
    public async Task UntrustedRecordAloneOverLimit_NothingDeleted_LimitNotReached_AC6()
    {
        var world = World();
        var rec = Record(world, CRoot, TimeSpan.FromDays(60), [new Spec(1, 12 * G)], untrusted: true);
        var before = world.Mutations.All.Count;

        var report = await world.CreateStore().PurgeOverLimitAsync(Ct);

        Assert.Empty(world.Mutations.All.Skip(before));
        Assert.False(Gone(world, rec));
        Assert.False(report.LimitReached);
        Assert.Equal(QuarantineLimitBlockers.UntrustedRecords, report.Blockers);
    }

    [Fact]
    public async Task TwoVolumes_OneLimit_RecordAcrossVolumesPurgedAsOne_AC7()
    {
        var world = new QuarantineWorld().WithRoot(CRoot).WithRoot(DRoot);
        SetLimit(world, 10 * G);
        var op = Guid.CreateVersion7(world.Clock.GetUtcNow() - TimeSpan.FromDays(30));
        var started = world.Clock.GetUtcNow() - TimeSpan.FromDays(30);
        var onC = Record(world, CRoot, TimeSpan.FromDays(30), [new Spec(1, 2 * G)], op: op);
        var onD = $@"{DRoot}\{op:D}";
        world.AddRecord(DRoot, op,
        [
            ManifestCodec.EncodeHeader(new QuarantineHeader(op, Info(), started, ManifestCodec.SchemaVersion)),
            world.Planned(1, @"D:\Games\a.bin", 5 * G),
            world.Outcome(1, QuarantineOutcome.Moved),
        ]);
        world.Fs.AddFile($@"{onD}\files\1\data.bin", "x");
        var newer = Days(world, 10, new Spec(1, 6 * G));

        var report = await world.CreateStore().PurgeOverLimitAsync(Ct);

        Assert.Equal(7 * G, report.Purge.FreedBytes);
        Assert.True(Gone(world, onC));
        Assert.False(world.Fs.Exists($@"{onD}\files\1"));
        Assert.False(Gone(world, newer));
        Assert.Equal(2, world.Journal.Entries.Count(e => e.Kind == JournalActionKind.PurgedFromQuarantine));
    }

    [Fact]
    public async Task LimitChangedBetweenRuns_NewLimitApplied_AC8()
    {
        var world = World();
        var old = Days(world, 40, new Spec(1, 3 * G));
        var recent = Days(world, 5, new Spec(1, 3 * G));
        var store = world.CreateStore();

        await store.PurgeOverLimitAsync(Ct);
        Assert.False(Gone(world, old));

        SetLimit(world, 4 * G);
        var report = await store.PurgeOverLimitAsync(Ct);

        Assert.True(Gone(world, old));
        Assert.False(Gone(world, recent));
        Assert.True(report.LimitReached);
    }

    [Fact]
    public async Task WholeRecordPurged_EvenWhenLimitReachedInsideIt_RecordFolderRemoved()
    {
        var world = World();
        var rec = Days(world, 40, new Spec(1, 3 * G), new Spec(2, 3 * G), new Spec(3, 3 * G));
        Days(world, 20, new Spec(1, 3 * G));

        var report = await world.CreateStore().PurgeOverLimitAsync(Ct); // 12 GB: after the first item 9 GB <= 10 GB

        Assert.Equal(3, report.Purge.ItemsPurged);
        Assert.Equal(1, report.Purge.RecordsRemoved);
        Assert.False(world.Fs.Exists(rec.Folder));
    }

    [Fact]
    public async Task SlotOutsideLayout_Corrupt_NothingDeleted_AC9()
    {
        var world = World();
        var rec = Days(world, 40, new Spec(1, 12 * G, CreateSlot: false, Slot: @"..\..\Windows\x"));
        world.Fs.AddFile(@"C:\Windows\x\a.dll", "a");
        var before = world.Mutations.All.Count;

        var report = await world.CreateStore().PurgeOverLimitAsync(Ct);

        Assert.Equal(1, report.Purge.Errors);
        Assert.Empty(world.Mutations.All.Skip(before));
        Assert.True(world.Fs.Exists(rec.Manifest));
        Assert.False(report.LimitReached);
    }

    [Fact]
    public async Task LinksInSlot_RemovedThemselves_TargetsUntouched_AC9()
    {
        var world = World();
        var rec = Days(world, 40, new Spec(1, 12 * G));
        world.Fs.AddFile(@"C:\Windows\System32\keep.dll", "dll");
        world.Fs.AddJunction(rec.SlotOf(1) + @"\jct", @"C:\Windows\System32");
        world.Fs.InjectFault(FakeFileSystemOperation.EnumerateDirectory, rec.SlotOf(1) + @"\jct", IoErrorKind.Other, times: 10);
        var before = world.Mutations.All.Count;

        var report = await world.CreateStore().PurgeOverLimitAsync(Ct);

        Assert.Equal(1, report.Purge.ItemsPurged);
        Assert.True(world.Fs.Exists(@"C:\Windows\System32\keep.dll"));
        Assert.DoesNotContain(world.Mutations.All.Skip(before), m => m.Target.StartsWith(@"C:\Windows", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task BusySlot_StaysInQuarantine_NextRecordPurged_AC9()
    {
        var world = World(limit: 5 * G);
        var busy = Days(world, 40, new Spec(1, 4 * G));
        var next = Days(world, 20, new Spec(1, 4 * G));
        world.Fs.MarkBusy(busy.SlotOf(1) + @"\data.bin");

        var report = await world.CreateStore().PurgeOverLimitAsync(Ct);

        Assert.Equal(1, report.Purge.Busy);
        Assert.False(Gone(world, busy));
        Assert.True(Gone(world, next));
        Assert.True(report.LimitReached);
    }

    [Fact]
    public async Task JournalFails_RunStops_NothingFurtherDeleted_AC9()
    {
        var world = World(limit: 1);
        var first = Days(world, 40, new Spec(1, 3 * G));
        var second = Days(world, 20, new Spec(1, 3 * G));
        world.Journal.Fail = true;

        var report = await world.CreateStore().PurgeOverLimitAsync(Ct);

        Assert.True(report.Purge.Stopped);
        Assert.True(Gone(world, first));
        Assert.False(Gone(world, second));
        Assert.False(report.LimitReached);
        Assert.True((report.Blockers & QuarantineLimitBlockers.Errors) != 0);
    }

    [Fact]
    public async Task ManifestWriteFails_RunStops_NothingFurtherDeleted_AC9()
    {
        var world = World(limit: 1);
        var first = Days(world, 40, new Spec(1, 3 * G));
        var second = Days(world, 20, new Spec(1, 3 * G));
        world.Fs.InjectFault(FakeFileSystemOperation.AppendLine, first.Manifest, IoErrorKind.DiskFull, times: 10);

        var report = await world.CreateStore().PurgeOverLimitAsync(Ct);

        Assert.True(report.Purge.Stopped);
        Assert.False(Gone(world, second));
    }

    [Fact]
    public async Task Scheduler_LimitRunsAfterAgePurge_NotBeforeReconcile_AC10()
    {
        var clock = Uninstaller.Testing.TestClock.Create();
        var store = Substitute.For<IQuarantineStore>();
        var reconcile = new TaskCompletionSource<QuarantineReconcileReport>();
        var order = new List<string>();
        store.ReconcileAsync().Returns(reconcile.Task);
        store.PurgeExpiredAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            lock (order) { order.Add("age"); }
            return Task.FromResult(QuarantinePurgeReport.Empty);
        });
        store.PurgeOverLimitAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            lock (order) { order.Add("limit"); }
            return Task.FromResult(QuarantineLimitReport.NotRun);
        });
        using var scheduler = new QuarantinePurgeScheduler(store, clock, NullLogger<QuarantinePurgeScheduler>.Instance);

        _ = scheduler.Start();
        await Task.Delay(100, Ct);
        lock (order) { Assert.Empty(order); }

        reconcile.SetResult(QuarantineReconcileReport.Empty);
        for (var i = 0; i < 200; i++)
        {
            lock (order) { if (order.Count == 2) { break; } }
            await Task.Delay(25, Ct);
        }

        lock (order) { Assert.Equal(["age", "limit"], order); }
    }
}
