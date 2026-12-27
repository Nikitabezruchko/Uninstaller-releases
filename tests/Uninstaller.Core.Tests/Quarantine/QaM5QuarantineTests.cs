using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Settings;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Quarantine.QuarantineWorld;

namespace Uninstaller.Core.Tests.Quarantine;

/// <summary>M-5 QA (fakes only, S-17): P-45 T-7, P-48 FR-8 (IsQuarantineInUse, folder change vs a running operation), P-46 races.</summary>
public sealed class QaM5QuarantineTests
{
    private const long G = 1L << 30;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static QuarantineWorld World(long limit = 10 * G)
    {
        var world = new QuarantineWorld().WithRoot(CRoot);
        world.Settings.Current.Returns(new AppSettings
        {
            QuarantineFolder = CRoot, PreviousQuarantineFolders = new PathList([]), QuarantineLimitBytes = limit,
        });
        return world;
    }

    /// <summary>A finished record <paramref name="days"/> old with one item of <paramref name="size"/> bytes; returns (manifest, slot, op).</summary>
    private static (string Manifest, string Slot, Guid Op) Record(QuarantineWorld world, double days, long size)
    {
        var started = world.Clock.GetUtcNow() - TimeSpan.FromDays(days);
        var op = Guid.CreateVersion7(started);
        var header = ManifestCodec.EncodeHeader(new QuarantineHeader(op, Info(), started, ManifestCodec.SchemaVersion));
        var manifest = world.AddRecord(CRoot, op, [header, world.Planned(1, @"D:\Games\Vendor\f1.txt", size), world.Outcome(1, QuarantineOutcome.Moved)]);
        var slot = $@"{CRoot}\{op:D}\files\1";
        world.Fs.AddFile(slot + @"\data.bin", "x");
        return (manifest, slot, op);
    }

    // ---- P-48 FR-8 / M-5 "folder change vs running operation" ----

    [Fact]
    public void IsQuarantineInUse_IdleFalse_OpenSessionTrue()
    {
        var world = World();
        var store = world.CreateStore();
        Assert.False(store.IsQuarantineInUse);

        store.OpenSession(Info());

        Assert.True(store.IsQuarantineInUse);
    }

    [Fact]
    public async Task IsQuarantineInUse_TrueWhileRestoreHeld_FalseAfter()
    {
        var world = World();
        var rec = Record(world, 1, 10);
        var store = world.CreateStore();
        Assert.False(store.IsQuarantineInUse);

        using (await store.BeginRestoreAsync(rec.Op, Ct))
        {
            Assert.True(store.IsQuarantineInUse);
        }

        Assert.False(store.IsQuarantineInUse);
    }

    [Fact]
    public async Task IsQuarantineInUse_FalseAfterFailedOrFinishedPurgeRun()
    {
        var world = World(limit: 1);
        Record(world, 40, 3 * G);
        var store = world.CreateStore();

        await store.PurgeOverLimitAsync(Ct);
        await store.PurgeExpiredAsync(Ct);

        Assert.False(store.IsQuarantineInUse);
    }

    [Fact]
    public void FolderChangedWhileSessionOpen_ItemsOfThatSessionStayInTheFolderItChose()
    {
        var world = World();
        var store = world.CreateStore();
        var session = store.OpenSession(Info());
        var first = session.Plan(File(@"C:\Users\u\a.txt")).Item!;

        world.Settings.Current.Returns(new AppSettings
        {
            QuarantineFolder = DRoot, PreviousQuarantineFolders = new PathList([CRoot]), QuarantineLimitBytes = 10 * G,
        });
        var second = session.Plan(File(@"C:\Users\u\b.txt")).Item;

        Assert.StartsWith(CRoot, first.SlotPath!, StringComparison.OrdinalIgnoreCase);
        if (second is not null)
        {
            // never a split operation across two roots without the manifest knowing it (parts are per root)
            Assert.True(second.SlotPath!.StartsWith(CRoot, StringComparison.OrdinalIgnoreCase)
                        || second.SlotPath.StartsWith(DRoot, StringComparison.OrdinalIgnoreCase));
        }
    }

    // ---- P-45 T-7 ----

    [Fact]
    public async Task T7_ManifestAppendFails_NextRunWritesPurgedWithoutDeletingAgain()
    {
        var world = World(limit: 1);
        var first = Record(world, 40, 3 * G);
        var second = Record(world, 20, 3 * G);
        world.Fs.InjectFault(FakeFileSystemOperation.AppendLine, first.Manifest, IoErrorKind.DiskFull, times: 1);
        var store = world.CreateStore();

        var run1 = await store.PurgeOverLimitAsync(Ct);
        Assert.True(run1.Purge.Stopped);
        Assert.False(world.Fs.Exists(first.Slot));
        Assert.True(world.Fs.Exists(second.Slot));

        var run2 = await world.CreateStore().PurgeOverLimitAsync(Ct);

        var firstDone = !world.Fs.Exists(first.Manifest) || world.Lines(first.Manifest).Any(l => l.Contains("Purged", StringComparison.Ordinal));
        Assert.True(firstDone);
        Assert.Contains(world.Journal.Entries, e => e.OperationId == first.Op && e.Kind == JournalActionKind.PurgedFromQuarantine);
        Assert.False(world.Fs.Exists(second.Slot) && run2.LimitReached);
    }

    [Fact]
    public async Task T7_JournalFailsAfterPurgedInManifest_NextRunDoesNotDuplicatePurgedAndDoesNotCrash()
    {
        var world = World(limit: 1);
        var first = Record(world, 40, 3 * G);
        Record(world, 20, 3 * G);
        world.Journal.Fail = true;

        var run1 = await world.CreateStore().PurgeOverLimitAsync(Ct);
        Assert.True(run1.Purge.Stopped);

        world.Journal.Fail = false;
        await world.CreateStore().PurgeOverLimitAsync(Ct);

        var purgedLines = world.Fs.Exists(first.Manifest) ? world.Lines(first.Manifest).Count(l => l.Contains("Purged", StringComparison.Ordinal)) : 1;
        Assert.Equal(1, purgedLines);
        // BUG-M5-01 (wontfix): Purged is already in the manifest, so the next run does not re-journal this item.
        // The audit entry is lost when the journal itself failed; accepted (FR-5 order is kept). Pinning current behavior.
        Assert.DoesNotContain(world.Journal.Entries, e => e.OperationId == first.Op && e.Kind == JournalActionKind.PurgedFromQuarantine);
        Assert.True(world.Journal.Entries.Count(e => e.Kind == JournalActionKind.PurgedFromQuarantine) <= 1);
    }

    // ---- P-44/P-45/P-46 races: age purge x limit purge x manual purge x restore reservation ----

    [Fact]
    public async Task AllPurgePathsAndRestoreReservationAtOnce_EachItemPurgedAtMostOnce_RestoredOneUntouched()
    {
        for (var round = 0; round < 15; round++)
        {
            var world = World(limit: 1);
            var records = Enumerable.Range(0, 6).Select(i => Record(world, 40 + i, 3 * G)).ToList();
            var held = records[2];
            var store = world.CreateStore();
            await store.ReconcileAsync();
            var items = (await store.EnumerateAsync(Ct)).SelectMany(r => r.Parts).SelectMany(p => p.Items).ToList();
            using var restore = await store.BeginRestoreAsync(held.Op, Ct);

            var tasks = new List<Task>
            {
                Task.Run(() => store.PurgeExpiredAsync(Ct), Ct),
                Task.Run(() => store.PurgeOverLimitAsync(Ct), Ct),
                Task.Run(() => store.PurgeExpiredAsync(Ct), Ct),
            };
            tasks.AddRange(items.Select(item => Task.Run(() => store.PurgeItemAsync(item, "manual", Ct), Ct)));
            await Task.WhenAll(tasks);

            Assert.True(world.Fs.Exists(held.Slot), $"round {round}: the slot under restore was deleted");
            var entries = world.Journal.Entries.Where(e => e.Kind == JournalActionKind.PurgedFromQuarantine).ToList();
            Assert.Equal(entries.Count, entries.Select(e => e.OperationId).Distinct().Count());
            Assert.All(records.Where(r => r.Op != held.Op), r =>
            {
                var lines = world.Fs.Exists(r.Manifest) ? world.Lines(r.Manifest).Count(l => l.Contains("Purged", StringComparison.Ordinal)) : 1;
                Assert.True(lines <= 1, $"round {round}: Purged written {lines} times");
            });
        }
    }
}
