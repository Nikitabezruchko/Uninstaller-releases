using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Settings;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Quarantine.QuarantineWorld;

namespace Uninstaller.Core.Tests.Quarantine;

/// <summary>F-041: the age purge and the shared slot purge. Fakes only (S-17): nothing is deleted on the real machine.</summary>
public sealed class QuarantinePurgeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Spec(
        int N, QuarantineOutcome? Outcome = QuarantineOutcome.Moved, string? Reason = null, bool CreateSlot = true, string? Slot = "auto", long Size = 10);

    private sealed record Rec(Guid Op, string Folder, string Manifest)
    {
        public string SlotOf(int n) => $@"{Folder}\files\{n}";
    }

    private static void SetRetention(QuarantineWorld world, int days) =>
        world.Settings.Current.Returns(new AppSettings { QuarantineFolder = CRoot, PreviousQuarantineFolders = new PathList([]), QuarantineRetentionDays = days });

    private static Rec Record(
        QuarantineWorld world, string root, double ageDays, Spec[] specs,
        bool header = true, int version = ManifestCodec.SchemaVersion, bool untrusted = false, bool damaged = false)
    {
        var started = world.Clock.GetUtcNow() - TimeSpan.FromDays(ageDays);
        var op = Guid.CreateVersion7(started);
        var lines = new List<string>();
        if (header)
        {
            lines.Add(ManifestCodec.EncodeHeader(new QuarantineHeader(op, Info(), started, version)));
        }

        foreach (var s in specs)
        {
            lines.Add(world.Planned(s.N, $@"D:\Games\Vendor\f{s.N}.txt", s.Size, slot: s.Slot));
            if (s.Outcome is { } outcome)
            {
                lines.Add(world.Outcome(s.N, outcome, s.Reason));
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

        var manifest = world.AddRecord(root, op, lines);
        var rec = new Rec(op, $@"{root}\{op:D}", manifest);
        foreach (var s in specs.Where(s => s.CreateSlot))
        {
            world.Fs.AddFile(rec.SlotOf(s.N) + @"\data.bin", "x");
        }

        return rec;
    }

    private static QuarantineWorld World(int days = 30)
    {
        var world = new QuarantineWorld().WithRoot(CRoot);
        SetRetention(world, days);
        return world;
    }

    private static int Deletions(QuarantineWorld world, string under) =>
        world.MutationsUnder(under).Count(m => m.IsHardDeletion || m.Kind == MutationKind.AppendLine);

    private static async Task<QuarantineItemState[]> States(QuarantineStore store) =>
        [.. (await store.EnumerateAsync(Ct)).SelectMany(r => r.Parts).SelectMany(p => p.Items).Select(i => i.State)];

    [Fact]
    public async Task AgeBoundary_31And30Purged_29Kept_JournaledWithAge_AC1()
    {
        var world = World();
        var old = Record(world, CRoot, 31, [new Spec(1)]);
        var exact = Record(world, CRoot, 30, [new Spec(1)]);
        var young = Record(world, CRoot, 29, [new Spec(1)]);
        var store = world.CreateStore();

        var report = await store.PurgeExpiredAsync(Ct);

        Assert.Equal(2, report.ItemsPurged);
        Assert.Equal(20, report.FreedBytes);
        Assert.False(world.Fs.Exists(old.SlotOf(1)));
        Assert.False(world.Fs.Exists(exact.SlotOf(1)));
        Assert.True(world.Fs.Exists(young.SlotOf(1)));
        Assert.Contains(world.Lines(young.Manifest), l => l.Contains("Moved", StringComparison.Ordinal));
        var journal = world.Journal.Entries.Where(e => e.Kind == JournalActionKind.PurgedFromQuarantine).ToList();
        Assert.Equal(2, journal.Count);
        Assert.All(journal, e => Assert.Equal(("age", "10"), (e.Data["reason"], e.Data["size"])));
        Assert.All(journal, e => Assert.Equal(@"D:\Games\Vendor\f1.txt", e.Target!.Path));
        Assert.Equal(1, (await States(store)).Count(s => s == QuarantineItemState.InQuarantine));
    }

    [Fact]
    public async Task OnlyInQuarantineItemsPurged_PendingUnfinishedFailedUntouched_FolderStays_AC3()
    {
        var world = World();
        var rec = Record(world, CRoot, 40,
        [
            new Spec(1, QuarantineOutcome.PendingReboot), new Spec(2, Outcome: null), new Spec(3, QuarantineOutcome.Failed, "InterruptedNotMoved"),
            new Spec(4), new Spec(5, QuarantineOutcome.Moved, "PendingScheduleFailed"),
        ]);

        var report = await world.CreateStore().PurgeExpiredAsync(Ct);

        Assert.Equal(1, report.ItemsPurged);
        foreach (var n in new[] { 1, 2, 3, 5 })
        {
            Assert.True(world.Fs.Exists(rec.SlotOf(n)), $"slot {n}");
        }

        Assert.False(world.Fs.Exists(rec.SlotOf(4)));
        Assert.True(world.Fs.Exists(rec.Manifest));
    }

    [Theory]
    [InlineData("untrusted")]
    [InlineData("damaged")]
    [InlineData("noheader")]
    [InlineData("incompatible")]
    public async Task UntrustedDamagedNoHeaderIncompatibleRecord_NothingDeleted_AC4(string kind)
    {
        var world = World();
        var rec = Record(world, CRoot, 60, [new Spec(1)],
            header: kind != "noheader", version: kind == "incompatible" ? 2 : ManifestCodec.SchemaVersion, untrusted: kind == "untrusted", damaged: kind == "damaged");
        var before = world.Mutations.All.Count;

        var report = await world.CreateStore().PurgeExpiredAsync(Ct);

        Assert.Equal(0, report.ItemsPurged);
        Assert.Empty(world.Mutations.All.Skip(before));
        Assert.True(world.Fs.Exists(rec.SlotOf(1)));
    }

    [Fact]
    public async Task RootNotTrustedAsIs_NothingDeleted_AC4()
    {
        var world = new QuarantineWorld();
        world.Fs.AddDirectory(CRoot, FileAttributes.Hidden | FileAttributes.System); // no protected ACL: a weakened root
        SetRetention(world, 30);
        var rec = Record(world, CRoot, 60, [new Spec(1)]);
        var before = world.Mutations.All.Count;

        var report = await world.CreateStore().PurgeExpiredAsync(Ct);

        Assert.Equal(0, report.ItemsPurged);
        Assert.Empty(world.Mutations.All.Skip(before));
        Assert.True(world.Fs.Exists(rec.SlotOf(1)));
    }

    [Fact]
    public async Task LinksInSlot_RemovedThemselves_TargetsNotEntered_AC5()
    {
        var world = World();
        var rec = Record(world, CRoot, 40, [new Spec(1)]);
        world.Fs.AddFile(@"C:\Windows\System32\keep.dll", "dll").AddFile(@"C:\Users\u\secret.txt", "s");
        world.Fs.AddJunction(rec.SlotOf(1) + @"\jct", @"C:\Windows\System32");
        world.Fs.AddSymbolicLink(rec.SlotOf(1) + @"\sym", @"C:\Users\u\secret.txt", isDirectory: false);
        // Entering or reading through a link would hit these faults and fail the purge.
        world.Fs.InjectFault(FakeFileSystemOperation.EnumerateDirectory, rec.SlotOf(1) + @"\jct", IoErrorKind.Other, times: 10);
        world.Fs.InjectFault(FakeFileSystemOperation.ListQuarantineSource, rec.SlotOf(1) + @"\jct", IoErrorKind.Other, times: 10);
        world.Fs.InjectFault(FakeFileSystemOperation.ReadAllBytes, rec.SlotOf(1) + @"\sym", IoErrorKind.Other, times: 10);
        var before = world.Mutations.All.Count;

        var report = await world.CreateStore().PurgeExpiredAsync(Ct);

        Assert.Equal(1, report.ItemsPurged);
        Assert.False(world.Fs.Exists(rec.SlotOf(1)));
        Assert.True(world.Fs.Exists(@"C:\Windows\System32\keep.dll"));
        Assert.True(world.Fs.Exists(@"C:\Users\u\secret.txt"));
        var after = world.Mutations.All.Skip(before).ToList();
        Assert.Equal(2, after.Count(m => m.Kind == MutationKind.DeleteReparsePoint));
        Assert.DoesNotContain(after, m => m.Target.StartsWith(@"C:\Windows", StringComparison.OrdinalIgnoreCase) || m.Target.StartsWith(@"C:\Users", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SlotItselfALink_OnlyLinkDeleted_AC5()
    {
        var world = World();
        var rec = Record(world, CRoot, 40, [new Spec(1, CreateSlot: false)]);
        world.Fs.AddFile(@"C:\Windows\System32\keep.dll", "dll");
        world.Fs.AddJunction(rec.SlotOf(1), @"C:\Windows\System32");

        var report = await world.CreateStore().PurgeExpiredAsync(Ct);

        Assert.Equal(1, report.ItemsPurged);
        Assert.True(world.Fs.Exists(@"C:\Windows\System32\keep.dll"));
        Assert.False(world.Fs.Exists(rec.SlotOf(1)));
    }

    [Theory]
    [InlineData(@"..\..\Windows\x")]
    [InlineData(@"C:\Windows\System32")]
    [InlineData(@"files\..\..\x")]
    [InlineData(@"registry\1")]
    public async Task SlotOutsideLayout_Corrupt_NothingDeleted_AC6(string slot)
    {
        var world = World();
        var rec = Record(world, CRoot, 40, [new Spec(1, CreateSlot: false, Slot: slot)]);
        world.Fs.AddFile(@"C:\Windows\x\a.dll", "a").AddFile(@"C:\Windows\System32\keep.dll", "k");
        var before = world.Mutations.All.Count;

        var report = await world.CreateStore().PurgeExpiredAsync(Ct);

        Assert.Equal(0, report.ItemsPurged);
        Assert.Equal(1, report.Errors);
        Assert.Empty(world.Mutations.All.Skip(before));
        Assert.True(world.Fs.Exists(rec.Manifest));
    }

    [Fact]
    public async Task SlotFolderIsALink_Corrupt_NothingDeletedBeyond_AC6()
    {
        var world = World();
        var rec = Record(world, CRoot, 40, [new Spec(1, CreateSlot: false)]);
        world.Fs.AddFile(@"C:\Windows\System32\1\victim.dll", "v");
        world.Fs.AddJunction(rec.Folder + @"\files", @"C:\Windows\System32");
        var before = world.Mutations.All.Count;

        var report = await world.CreateStore().PurgeExpiredAsync(Ct);

        Assert.Equal(0, report.ItemsPurged);
        Assert.Empty(world.Mutations.All.Skip(before));
        Assert.True(world.Fs.Exists(@"C:\Windows\System32\1\victim.dll"));
    }

    [Fact]
    public async Task BusySlot_StaysInQuarantine_RunContinues_NextRunRetries_AC7()
    {
        var world = World();
        var rec = Record(world, CRoot, 40, [new Spec(1), new Spec(2)]);
        world.Fs.MarkBusy(rec.SlotOf(1) + @"\data.bin");
        var store = world.CreateStore();

        var first = await store.PurgeExpiredAsync(Ct);

        Assert.Equal((1, 1), (first.ItemsPurged, first.Busy));
        Assert.Single(world.Journal.Entries, e => e.Kind == JournalActionKind.PurgedFromQuarantine);
        Assert.Equal([QuarantineItemState.InQuarantine, QuarantineItemState.Purged], await States(store));

        world.Fs.ReleaseBusy(rec.SlotOf(1) + @"\data.bin");
        var second = await store.PurgeExpiredAsync(Ct);
        Assert.Equal((1, 1), (second.ItemsPurged, second.RecordsRemoved));
        Assert.False(world.Fs.Exists(rec.Folder));
    }

    [Fact]
    public async Task SlotAlreadyGone_PurgedWrittenWithoutDeleting_AC7_AC9()
    {
        var world = World();
        var rec = Record(world, CRoot, 40, [new Spec(1, CreateSlot: false), new Spec(2)]); // a crash after deleting slot 1, before Purged
        var store = world.CreateStore();

        var report = await store.PurgeExpiredAsync(Ct);

        Assert.Equal(2, report.ItemsPurged);
        Assert.Equal(2, world.Journal.Entries.Count(e => e.Kind == JournalActionKind.PurgedFromQuarantine));
        Assert.DoesNotContain(world.MutationsUnder(rec.SlotOf(1)), m => m.IsHardDeletion);
        Assert.Equal(1, report.RecordsRemoved); // both items are Purged: the record folder ended (FR-6)
        Assert.False(world.Fs.Exists(rec.Folder));
    }

    [Fact]
    public async Task UserWritableSlotWithReadOnlyExe_DeletedAsData_RootAclUntouched_AC8()
    {
        var world = World();
        var rec = Record(world, CRoot, 40, [new Spec(1)]);
        world.Fs.AddFile(rec.SlotOf(1) + @"\payload.exe", "MZ");
        world.Fs.SetAttributes(rec.SlotOf(1) + @"\payload.exe", FileAttributes.ReadOnly);
        world.Fs.SetOwner(rec.SlotOf(1), UserSid);
        var before = world.Mutations.All.Count;

        var report = await world.CreateStore().PurgeExpiredAsync(Ct);

        Assert.Equal(1, report.ItemsPurged);
        Assert.False(world.Fs.Exists(rec.SlotOf(1)));
        var after = world.Mutations.All.Skip(before).ToList();
        Assert.DoesNotContain(after, m => m.Kind is MutationKind.CreateProtectedDirectory or MutationKind.CreateNewProtectedDirectory);
        Assert.DoesNotContain(after, m => m.Kind == MutationKind.SetAttributes && m.Target.Equals(CRoot, StringComparison.OrdinalIgnoreCase));    }

    [Fact]
    public async Task JournalFails_RunStopsAtThatItem_OthersKept_AC10()
    {
        var world = World();
        var rec = Record(world, CRoot, 40, [new Spec(1), new Spec(2), new Spec(3)]);
        world.Journal.Fail = true;

        var report = await world.CreateStore().PurgeExpiredAsync(Ct);

        Assert.True(report.Stopped);
        Assert.False(world.Fs.Exists(rec.SlotOf(1)));
        Assert.True(world.Fs.Exists(rec.SlotOf(2)));
        Assert.True(world.Fs.Exists(rec.SlotOf(3)));
    }

    [Fact]
    public async Task ManifestWriteFails_RunStops_NoFurtherDeletion_AC10()
    {
        var world = World();
        var rec = Record(world, CRoot, 40, [new Spec(1), new Spec(2)]);
        world.Fs.InjectFault(FakeFileSystemOperation.AppendLine, rec.Manifest, IoErrorKind.DiskFull, times: 10);

        var report = await world.CreateStore().PurgeExpiredAsync(Ct);

        Assert.True(report.Stopped);
        Assert.True(world.Fs.Exists(rec.SlotOf(2)));
        Assert.DoesNotContain(world.Journal.Entries, e => e.Kind == JournalActionKind.PurgedFromQuarantine);
    }

    [Fact]
    public async Task AllItemsDead_RecordFolderRemoved_RootAndMarkerStay_JournalKept_AC11()
    {
        var world = World();
        var done = Record(world, CRoot, 40, [new Spec(1, QuarantineOutcome.Restored, CreateSlot: false), new Spec(2)]);
        var alive = Record(world, CRoot, 40, [new Spec(1), new Spec(2, QuarantineOutcome.PendingReboot)]);

        var report = await world.CreateStore().PurgeExpiredAsync(Ct);

        Assert.Equal(1, report.RecordsRemoved);
        Assert.False(world.Fs.Exists(done.Folder));
        Assert.True(world.Fs.Exists(alive.Manifest));
        Assert.True(world.Fs.Exists(CRoot));
        Assert.True(world.Fs.Exists(CRoot + @"\" + QuarantineMarker.FileName));
        Assert.Contains(world.Journal.Entries, e => e.Kind == JournalActionKind.PurgedFromQuarantine && e.OperationId == done.Op);
    }

    [Fact]
    public async Task RemoveFinishedRecord_AllDead_ShellRemoved_AliveOrForeignOrUnknown_Refused_F043()
    {
        var world = World();
        var done = Record(world, CRoot, 1, [new Spec(1, QuarantineOutcome.Purged, CreateSlot: false), new Spec(2, QuarantineOutcome.Purged, CreateSlot: false)]);
        // P-94: a restored item stays listed (it can be removed again), so it keeps its record until the user hides it.
        var restored = Record(world, CRoot, 1, [new Spec(1, QuarantineOutcome.Restored, CreateSlot: false), new Spec(2, QuarantineOutcome.Purged, CreateSlot: false)]);
        var alive = Record(world, CRoot, 1, [new Spec(1, QuarantineOutcome.Purged, CreateSlot: false), new Spec(2)]);
        var foreign = Record(world, CRoot, 1, [new Spec(1, QuarantineOutcome.Purged, CreateSlot: false)]);
        world.Fs.AddFile(foreign.Folder + @"\notes.txt", "user");
        var store = world.CreateStore();

        Assert.False(await store.RemoveFinishedRecordAsync(alive.Op, Ct));
        Assert.False(await store.RemoveFinishedRecordAsync(restored.Op, Ct));
        Assert.True(world.Fs.Exists(restored.Manifest));
        Assert.False(await store.RemoveFinishedRecordAsync(foreign.Op, Ct));
        Assert.False(await store.RemoveFinishedRecordAsync(Guid.NewGuid(), Ct));
        Assert.True(world.Fs.Exists(alive.Manifest));
        Assert.True(world.Fs.Exists(foreign.Folder + @"\notes.txt"));

        Assert.True(await store.RemoveFinishedRecordAsync(done.Op, Ct));

        Assert.False(world.Fs.Exists(done.Folder));
        Assert.True(world.Fs.Exists(CRoot + @"\" + QuarantineMarker.FileName));
    }

    [Fact]
    public async Task FolderWithForeignContent_NotRemovedAsShell_AC11()
    {
        var world = World();
        var rec = Record(world, CRoot, 40, [new Spec(1)]);
        world.Fs.AddFile(rec.Folder + @"\notes.txt", "user");

        var report = await world.CreateStore().PurgeExpiredAsync(Ct);

        Assert.Equal((1, 0), (report.ItemsPurged, report.RecordsRemoved));
        Assert.True(world.Fs.Exists(rec.Folder + @"\notes.txt"));
    }

    [Fact]
    public async Task FutureHeaderKept_ChangedRetentionApplied_AC12()
    {
        var world = World();
        var future = Record(world, CRoot, -5, [new Spec(1)]);
        var tenDays = Record(world, CRoot, 10, [new Spec(1)]);
        var store = world.CreateStore();

        var first = await store.PurgeExpiredAsync(Ct);
        SetRetention(world, 7);
        var second = await store.PurgeExpiredAsync(Ct);

        Assert.Equal(0, first.ItemsPurged);
        Assert.Equal(1, second.ItemsPurged);
        Assert.True(world.Fs.Exists(future.SlotOf(1)));
        Assert.False(world.Fs.Exists(tenDays.SlotOf(1)));
    }

    [Fact]
    public async Task RecordOfThisRunAndRecordBeingRestored_Skipped_AC13()
    {
        var world = World();
        var store = world.CreateStore();
        world.Fs.AddFile(@"D:\Games\Vendor\a.txt", "a");
        var session = store.OpenSession(Info());
        var handle = session.Plan(File(@"D:\Games\Vendor\a.txt")).Item!;
        world.Fs.Move(@"D:\Games\Vendor\a.txt", handle.SlotPath!);
        Assert.Null(session.Complete(handle, QuarantineOutcome.Moved));
        var restoring = Record(world, CRoot, 40, [new Spec(1)]);
        world.Clock.Advance(TimeSpan.FromDays(31));

        using (await store.BeginRestoreAsync(restoring.Op, Ct))
        {
            var report = await store.PurgeExpiredAsync(Ct);
            Assert.Equal(0, report.ItemsPurged);
        }

        Assert.True(world.Fs.Exists(handle.SlotPath!));
        Assert.True(world.Fs.Exists(restoring.SlotOf(1)));
        var after = await store.PurgeExpiredAsync(Ct);
        Assert.Equal(1, after.ItemsPurged); // the restore ended: the old record goes, the live operation of this run stays
        Assert.True(world.Fs.Exists(handle.SlotPath!));
    }

    [Fact]
    public async Task CancelledAfterSecondItem_ProcessedPurged_RestUntouched_AC14()
    {
        var world = World();
        var rec = Record(world, CRoot, 40, [new Spec(1), new Spec(2), new Spec(3), new Spec(4), new Spec(5)]);
        using var cts = new CancellationTokenSource();
        var written = 0;
        var journal = Substitute.For<IJournal>();
        journal.WriteAsync(Arg.Any<JournalEntry>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (++written == 2)
            {
                cts.Cancel();
            }

            return Task.FromResult(JournalWriteResult.Success);
        });
        var store = new QuarantineStore(world.Fs, world.System.Registry, world.System.Environment, world.Settings, world.Guard, journal, world.Clock, [], NullLogger<QuarantineStore>.Instance);

        var report = await store.PurgeExpiredAsync(cts.Token);

        Assert.True(report.Cancelled);
        Assert.Equal(2, report.ItemsPurged);
        Assert.False(world.Fs.Exists(rec.SlotOf(1)));
        Assert.False(world.Fs.Exists(rec.SlotOf(2)));
        Assert.True(world.Fs.Exists(rec.SlotOf(3)));
        Assert.True(world.Fs.Exists(rec.SlotOf(5)));
    }

    [Fact]
    public async Task PreviousFolder_TrustedPurged_DisallowedUntouched_AC15()
    {
        var world = World();
        world.WithRoot(@"C:\OldQ").WithRoot(@"C:\Windows\BadQuarantine");
        world.SetQuarantine(CRoot, @"C:\OldQ", @"C:\Windows\BadQuarantine");
        world.Settings.Current.Returns(new AppSettings
        {
            QuarantineFolder = CRoot,
            PreviousQuarantineFolders = new PathList([@"C:\OldQ", @"C:\Windows\BadQuarantine"]),
            QuarantineRetentionDays = 30,
        });
        var good = Record(world, @"C:\OldQ", 40, [new Spec(1)]);
        var bad = Record(world, @"C:\Windows\BadQuarantine", 40, [new Spec(1)]);
        var before = world.Mutations.All.Count;

        var report = await world.CreateStore().PurgeExpiredAsync(Ct);

        Assert.Equal(1, report.ItemsPurged);
        Assert.False(world.Fs.Exists(good.SlotOf(1)));
        Assert.True(world.Fs.Exists(bad.SlotOf(1)));
        Assert.Equal(0, Deletions(world, bad.Folder));
        Assert.True(world.Mutations.All.Count > before);
    }

    [Fact]
    public async Task PurgeItem_SharedMechanism_ManualReasonRecorded_StaleItemRefused()
    {
        var world = World();
        var rec = Record(world, CRoot, 1, [new Spec(1)]);
        var store = world.CreateStore();
        var item = (await store.EnumerateAsync(Ct)).Single().Parts.Single().Items.Single();

        var first = await store.PurgeItemAsync(item, QuarantinePurgeReasons.Manual, Ct);
        var again = await store.PurgeItemAsync(item, QuarantinePurgeReasons.Manual, Ct); // stale: now purged

        Assert.True(first.IsPurged);
        Assert.Equal(QuarantinePurgeStatus.Skipped, again.Status);
        Assert.Equal("manual", Assert.Single(world.Journal.Entries, e => e.Kind == JournalActionKind.PurgedFromQuarantine).Data["reason"]);
        Assert.False(world.Fs.Exists(rec.SlotOf(1)));
    }

    [Fact]
    public async Task RestoreStartsWhilePurgeDeletes_WaitsForPurge_NoPurgedAfterRestored_S1_1()
    {
        var world = World();
        var rec = Record(world, CRoot, 40, [new Spec(1)]);
        var slot = rec.SlotOf(1);

        // The purge is held at its last step (the journal): the reservation of the operation must still be in force there.
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var journal = Substitute.For<IJournal>();
        journal.WriteAsync(Arg.Any<JournalEntry>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            entered.SetResult();
            await release.Task;
            return JournalWriteResult.Success;
        });
        var store = new QuarantineStore(world.Fs, world.System.Registry, world.System.Environment, world.Settings, world.Guard, journal, world.Clock, [], NullLogger<QuarantineStore>.Instance);
        var item = (await store.EnumerateAsync(Ct)).Single().Parts.Single().Items.Single();

        var purge = Task.Run(() => store.PurgeExpiredAsync(Ct), Ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var restore = store.BeginRestoreAsync(rec.Op, Ct);
        await Task.Delay(150, Ct);
        Assert.False(restore.IsCompleted); // the restore may not start until the purge ends

        release.SetResult();
        var report = await purge;
        using var scope = await restore;

        Assert.Equal(1, report.ItemsPurged);
        Assert.False(world.Fs.Exists(slot));
        Assert.Equal(QuarantinePurgeStatus.Skipped, (await store.PurgeItemAsync(item, QuarantinePurgeReasons.Manual, Ct)).Status);
    }

    [Fact]
    public async Task RootSecuredBetweenTwoItems_TheRestOfTheUntrustedRecordStays_S1O1()
    {
        var world = World();
        var rec = Record(world, CRoot, 40, [new Spec(1), new Spec(2)]);
        QuarantineStore? store = null;
        var weakened = false;
        var journal = Substitute.For<IJournal>();
        journal.WriteAsync(Arg.Any<JournalEntry>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (!weakened)
            {
                weakened = true; // after the first item: the ACL of the root is weakened and a removal secures it
                world.Fs.GrantUsersWrite(CRoot);
                Assert.NotNull(store!.OpenSession(Info()).Plan(File(@"C:\Games\a.txt")).Item);
            }

            return JournalWriteResult.Success;
        });
        store = new QuarantineStore(world.Fs, world.System.Registry, world.System.Environment, world.Settings, world.Guard, journal, world.Clock, [], NullLogger<QuarantineStore>.Instance);

        var report = await store.PurgeExpiredAsync(Ct);

        Assert.True(weakened);
        Assert.Equal(1, report.ItemsPurged);
        Assert.True(world.Fs.Exists(rec.SlotOf(2)));
    }

    [Fact]
    public async Task WaitingRestore_StopsManualPurgeBeforeNextItem()
    {
        var world = World();
        var rec = Record(world, CRoot, 1, [new Spec(1), new Spec(2), new Spec(3)]);
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var journal = Substitute.For<IJournal>();
        journal.WriteAsync(Arg.Any<JournalEntry>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            entered.TrySetResult();
            await release.Task;
            return JournalWriteResult.Success;
        });
        var store = new QuarantineStore(world.Fs, world.System.Registry, world.System.Environment, world.Settings, world.Guard, journal, world.Clock, [], NullLogger<QuarantineStore>.Instance);
        var items = (await store.EnumerateAsync(Ct)).Single().Parts.Single().Items;
        var results = new List<QuarantinePurgeStatus>();

        var purge = Task.Run(() => store.PurgeItemsAsync(items, QuarantinePurgeReasons.Manual, _ => true, (_, r) => results.Add(r.Status), Ct), Ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var restore = store.BeginRestoreAsync(rec.Op, Ct);
        await Task.Delay(100, Ct);
        release.SetResult();
        await purge;
        using var scope = await restore.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal([QuarantinePurgeStatus.Purged, QuarantinePurgeStatus.Skipped, QuarantinePurgeStatus.Skipped], results);
        Assert.True(world.Fs.Exists(rec.SlotOf(2)));
    }

    [Fact]
    public async Task WaitingRestore_StopsAgePurgeBeforeNextItem_RestoreProceeds_P44R21()
    {
        var world = World();
        var rec = Record(world, CRoot, 40, [new Spec(1), new Spec(2), new Spec(3)]);
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var journal = Substitute.For<IJournal>();
        journal.WriteAsync(Arg.Any<JournalEntry>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            entered.TrySetResult();
            await release.Task;
            return JournalWriteResult.Success;
        });
        var store = new QuarantineStore(world.Fs, world.System.Registry, world.System.Environment, world.Settings, world.Guard, journal, world.Clock, [], NullLogger<QuarantineStore>.Instance);

        var purge = Task.Run(() => store.PurgeExpiredAsync(Ct), Ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var restore = store.BeginRestoreAsync(rec.Op, Ct);
        await Task.Delay(100, Ct);
        release.SetResult();
        var report = await purge;
        using var scope = await restore.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(1, report.ItemsPurged); // the first item only: the waiting restore won the record
        Assert.True(world.Fs.Exists(rec.SlotOf(2)));
        Assert.True(world.Fs.Exists(rec.SlotOf(3)));
    }

    [Fact]
    public async Task LiveSession_ReportedUntilTheRemovalEnds_PurgeStillSkipsItThisRun_F043()
    {
        var world = World();
        var store = world.CreateStore();
        world.Fs.AddFile(@"D:\Games\Vendor\a.txt", "a");
        var session = store.OpenSession(Info());
        Assert.True(store.IsOperationLive(session.OperationId));

        session.End();

        Assert.False(store.IsOperationLive(session.OperationId));
        Assert.True(store.IsOperationBusy(session.OperationId)); // F-041 FR-3: this run's records are still left to a later run
        using (await store.BeginRestoreAsync(session.OperationId, Ct))
        {
            Assert.True(store.IsOperationLive(session.OperationId)); // being restored counts
        }
    }

    [Fact]
    public async Task PurgedNotAppendedOverRestored_StaleItemRefused_S1_1()
    {
        var world = World();
        var rec = Record(world, CRoot, 40, [new Spec(1)]);
        var store = world.CreateStore();
        var stale = (await store.EnumerateAsync(Ct)).Single().Parts.Single().Items.Single();
        Assert.Null(await store.AppendAsync(stale, QuarantineOutcome.Restored, null, Ct));
        var linesBefore = world.Lines(rec.Manifest).Length;

        var failure = await store.AppendAsync(stale, QuarantineOutcome.Purged, "age", Ct);

        Assert.Equal(QuarantineFailureKind.NotAppendable, failure!.Kind);
        Assert.Equal(linesBefore, world.Lines(rec.Manifest).Length);
    }

    [Fact]
    public async Task ForgedItem_RootOutsideListedRoots_Skipped_FreshSlotUsed_NotTheGivenOne()
    {
        var world = World();
        var rec = Record(world, CRoot, 40, [new Spec(1), new Spec(2)]);
        world.Fs.AddFile(@"C:\Windows\System32\keep.dll", "k");
        var store = world.CreateStore();
        var real = (await store.EnumerateAsync(Ct)).Single().Parts.Single().Items.First();
        var before = world.Mutations.All.Count;

        var foreignRoot = await store.PurgeItemAsync(real with { RootPath = @"C:\Windows" }, QuarantinePurgeReasons.Manual, Ct);
        var forgedSlot = await store.PurgeItemAsync(real with { Slot = @"..\..\Windows\System32" }, QuarantinePurgeReasons.Manual, Ct);

        Assert.Equal(QuarantinePurgeStatus.Skipped, foreignRoot.Status);
        Assert.True(forgedSlot.IsPurged); // only the slot written in the manifest (files\1) is deleted
        Assert.True(world.Fs.Exists(@"C:\Windows\System32\keep.dll"));
        Assert.False(world.Fs.Exists(rec.SlotOf(1)));
        Assert.True(world.Fs.Exists(rec.SlotOf(2)));
        Assert.DoesNotContain(world.Mutations.All.Skip(before), m => m.Target.StartsWith(@"C:\Windows", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>FR-4: the item was listed earlier; what is erased for good is decided only from what is on the disk now. Any doubt — nothing is touched.</summary>
    [Theory]
    [InlineData("root-not-trusted", QuarantinePurgeStatus.Skipped, "RootNotTrusted")]
    [InlineData("another-manifest", QuarantinePurgeStatus.Corrupt, "ManifestPathMismatch")]
    [InlineData("another-operation", QuarantinePurgeStatus.Corrupt, "ManifestPathMismatch")]
    [InlineData("damaged-since", QuarantinePurgeStatus.Skipped, "Record.Damaged")]
    [InlineData("no-such-item", QuarantinePurgeStatus.Corrupt, "ItemMissing")]
    [InlineData("record-is-a-link", QuarantinePurgeStatus.Corrupt, "RecordFolderNotPlain")]
    [InlineData("manifest-unreadable", QuarantinePurgeStatus.Failed, "CheckFailed")]
    [InlineData("manifest-gone", QuarantinePurgeStatus.Skipped, "ManifestMissing")]
    public async Task PurgeItem_AnyDoubt_NothingIsTouched(string doubt, QuarantinePurgeStatus status, string detail)
    {
        var world = World();
        var rec = Record(world, CRoot, 1, [new Spec(1)]);
        var other = Record(world, CRoot, 1, [new Spec(1)]);
        var store = world.CreateStore();
        var item = (await store.EnumerateAsync(Ct)).Single(r => r.OperationId == rec.Op).Parts.Single().Items.Single();
        switch (doubt)
        {
            case "root-not-trusted":
                world.Fs.SetOwner(CRoot, UserSid);
                break;
            case "another-manifest":
                item = item with { ManifestPath = rec.Folder + @"\files\manifest.jsonl" };
                break;
            case "another-operation":
                item = item with { OperationId = other.Op };
                break;
            case "damaged-since":
                world.Fs.AppendLine(rec.Manifest, "this is not json");
                world.Fs.AppendLine(rec.Manifest, world.Outcome(1, QuarantineOutcome.Moved));
                break;
            case "no-such-item":
                item = item with { Number = 7 };
                break;
            case "record-is-a-link":
                world.Fs.AddFile(@"C:\Elsewhere\manifest.jsonl", string.Join('\n', world.Lines(rec.Manifest)) + "\n");
                world.Fs.AddFile(@"C:\Elsewhere\files\1\data.bin", "x");
                world.Fs.ReplaceWithJunction(rec.Folder, @"C:\Elsewhere");
                break;
            case "manifest-unreadable":
                world.Fs.DenyAccess(rec.Manifest);
                break;
            case "manifest-gone":
                world.Fs.RemoveByAnotherProcess(rec.Manifest);
                break;
        }

        var before = world.Mutations.All.Count;

        var result = await store.PurgeItemAsync(item, QuarantinePurgeReasons.Manual, Ct);

        Assert.Equal((status, detail), (result.Status, result.Detail));
        Assert.Empty(world.Mutations.All.Skip(before));
        Assert.DoesNotContain(world.Journal.Entries, e => e.Kind == JournalActionKind.PurgedFromQuarantine);
        Assert.True(world.Fs.Exists(other.SlotOf(1)));
    }

    /// <summary>Between the checks and the deletion the slot became something else: the item stays and Purged is not written.</summary>
    [Fact]
    public async Task SlotChangesUnderTheDeletion_TheItemStays()
    {
        var world = World();
        var rec = Record(world, CRoot, 40, [new Spec(1), new Spec(2)]);
        world.Fs.InjectFault(FakeFileSystemOperation.DeleteFile, rec.SlotOf(1) + @"\data.bin", IoErrorKind.LinkInPath);
        var store = world.CreateStore();

        var report = await store.PurgeExpiredAsync(Ct);

        Assert.Equal((1, 1), (report.ItemsPurged, report.Errors));
        Assert.Equal([QuarantineItemState.InQuarantine, QuarantineItemState.Purged], await States(store));
        Assert.True(world.Fs.Exists(rec.SlotOf(1)));
    }

    /// <summary>Without the settings nobody knows for how long and how much is kept: nothing is erased by itself.</summary>
    [Fact]
    public async Task SettingsNotLoaded_NothingIsErasedByItself()
    {
        var world = World();
        var rec = Record(world, CRoot, 4000, [new Spec(1, Size: long.MaxValue / 2)]);
        world.Settings.Current.Returns(_ => throw new InvalidOperationException("The settings are not loaded."));
        var store = world.CreateStore();
        var before = world.Mutations.All.Count;

        Assert.Equal(0, (await store.PurgeExpiredAsync(Ct)).ItemsPurged);

        Assert.Empty(world.Mutations.All.Skip(before));
        Assert.True(world.Fs.Exists(rec.SlotOf(1)));
    }

    [Fact]
    public async Task RecordFolderIsAJunction_NothingDeleted()
    {
        var world = World();
        var op = Guid.CreateVersion7(world.Clock.GetUtcNow() - TimeSpan.FromDays(40));
        var started = world.Clock.GetUtcNow() - TimeSpan.FromDays(40);
        world.Fs.AddFile(@"C:\Elsewhere\manifest.jsonl", ManifestCodec.EncodeHeader(new QuarantineHeader(op, Info(), started, ManifestCodec.SchemaVersion)) + "\n"
            + world.Planned(1, @"D:\x.txt") + "\n" + world.Outcome(1, QuarantineOutcome.Moved) + "\n");
        world.Fs.AddFile(@"C:\Elsewhere\files\1\data.bin", "x");
        world.Fs.AddJunction($@"{CRoot}\{op:D}", @"C:\Elsewhere");
        var before = world.Mutations.All.Count;

        var report = await world.CreateStore().PurgeExpiredAsync(Ct);

        Assert.Equal(0, report.ItemsPurged);
        Assert.Empty(world.Mutations.All.Skip(before));
        Assert.True(world.Fs.Exists(@"C:\Elsewhere\files\1\data.bin"));
    }

    [Fact]
    public async Task ReadOnlyHardLinkInSlot_NotChanged_ItemStays()
    {
        var world = World();
        var rec = Record(world, CRoot, 40, [new Spec(1)]);
        world.Fs.AddFile(@"C:\Users\u\foreign.txt", "f");
        world.Fs.SetAttributes(@"C:\Users\u\foreign.txt", FileAttributes.ReadOnly);
        world.Fs.AddFile(rec.SlotOf(1) + @"\link.txt", "f");
        world.Fs.SetAttributes(rec.SlotOf(1) + @"\link.txt", FileAttributes.ReadOnly);
        world.Fs.SetHardLinkCount(rec.SlotOf(1) + @"\link.txt", 2);
        var before = world.Mutations.All.Count;

        var report = await world.CreateStore().PurgeExpiredAsync(Ct);

        Assert.Equal((0, 1), (report.ItemsPurged, report.Errors));
        Assert.DoesNotContain(world.Mutations.All.Skip(before), m => m.Kind == MutationKind.SetAttributes);
    }

    [Fact]
    public async Task Scheduler_WaitsForReconcile_ThenRunsDaily_AC2()
    {
        var clock = Uninstaller.Testing.TestClock.Create();
        var store = Substitute.For<IQuarantineStore>();
        var reconcile = new TaskCompletionSource<QuarantineReconcileReport>();
        var runs = 0;
        store.ReconcileAsync().Returns(reconcile.Task);
        store.PurgeExpiredAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Interlocked.Increment(ref runs);
            return Task.FromResult(QuarantinePurgeReport.Empty);
        });
        using var scheduler = new QuarantinePurgeScheduler(store, clock, NullLogger<QuarantinePurgeScheduler>.Instance);

        _ = scheduler.Start();
        await Task.Delay(100, Ct);
        Assert.Equal(0, Volatile.Read(ref runs));

        reconcile.SetResult(QuarantineReconcileReport.Empty);
        await WaitFor(() => Volatile.Read(ref runs) == 1);
        clock.Advance(QuarantinePurgeScheduler.Interval);
        await WaitFor(() => Volatile.Read(ref runs) == 2);
    }

    [Fact]
    public async Task P77_Scheduler_ErasesAfterTheReboot_AfterReconcileAndBeforeTheAgePurge()
    {
        var order = new List<string>();
        var store = Substitute.For<IQuarantineStore>();
        store.ReconcileAsync().Returns(Task.FromResult(QuarantineReconcileReport.Empty));
        store.PurgeAfterRebootAsync(Arg.Any<CancellationToken>()).Returns(_ => { lock (order) { order.Add("reboot"); } return Task.FromResult(QuarantinePurgeReport.Empty); });
        store.PurgeExpiredAsync(Arg.Any<CancellationToken>()).Returns(_ => { lock (order) { order.Add("age"); } return Task.FromResult(QuarantinePurgeReport.Empty); });
        using var scheduler = new QuarantinePurgeScheduler(store, TimeProvider.System, NullLogger<QuarantinePurgeScheduler>.Instance);

        _ = scheduler.Start();
        await WaitFor(() => { lock (order) { return order.Count >= 2; } });

        lock (order) { Assert.Equal(["reboot", "age"], order.Take(2)); }
    }

    [Fact]
    public async Task P77_Scheduler_PurgesCannotBeRecorded_TheFirstRunIsSkipped()
    {
        var clock = Uninstaller.Testing.TestClock.Create();
        var store = Substitute.For<IQuarantineStore>();
        var runs = 0;
        store.ReconcileAsync().Returns(Task.FromResult(QuarantineReconcileReport.Empty));
        store.PurgeAfterRebootAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(QuarantinePurgeReport.Empty with { Stopped = true }));
        store.PurgeExpiredAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Interlocked.Increment(ref runs);
            return Task.FromResult(QuarantinePurgeReport.Empty);
        });
        using var scheduler = new QuarantinePurgeScheduler(store, clock, NullLogger<QuarantinePurgeScheduler>.Instance);

        _ = scheduler.Start();
        await Task.Delay(200, Ct);
        Assert.Equal(0, Volatile.Read(ref runs));
        clock.Advance(QuarantinePurgeScheduler.Interval);

        await WaitFor(() => Volatile.Read(ref runs) == 1);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(25, Ct);
        }

        Assert.True(condition());
    }
    [Fact]
    public async Task AgeRun_ReadsTheManifestAFixedNumberOfTimes_BUG04301()
    {
        async Task<int> Reads(int items)
        {
            var world = World();
            var record = Record(world, CRoot, 31, [.. Enumerable.Range(1, items).Select(n => new Spec(n))]);
            var reads = 0;
            world.Fs.OnOperation = (operation, path) =>
            {
                if (operation == FakeFileSystemOperation.ReadAllBytes && path.Equals(record.Manifest, StringComparison.OrdinalIgnoreCase))
                {
                    reads++;
                }
            };
            Assert.Equal(items, (await world.CreateStore().PurgeExpiredAsync(Ct)).ItemsPurged);
            return reads;
        }

        Assert.Equal(await Reads(5), await Reads(20));
    }
}
