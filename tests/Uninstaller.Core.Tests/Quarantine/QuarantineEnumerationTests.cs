using System.Diagnostics;
using System.Text;
using Uninstaller.Core.Quarantine;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Quarantine.QuarantineWorld;

namespace Uninstaller.Core.Tests.Quarantine;

/// <summary>F-038 FR-11–FR-15: reading manifests, tolerant to cuts and damage; roots; grouping; sizes. Creates nothing.</summary>
public sealed class QuarantineEnumerationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CutLastLine_IgnoredWithoutDamage_AfterAppend_AllReadable_AC17()
    {
        var world = new QuarantineWorld().WithRoot(CRoot);
        var op = world.NewOperationId();
        var cut = world.Outcome(2, QuarantineOutcome.Moved);
        world.AddRecord(CRoot, op, [world.Header(op), world.Planned(1, @"C:\a.txt"), world.Planned(2, @"C:\b.txt"), world.Outcome(1, QuarantineOutcome.Moved)], cut[..15]);
        var store = world.CreateStore();

        var before = (await store.EnumerateAsync(Ct)).Single();
        var appended = await store.AppendAsync(before.Parts[0].Items[0], QuarantineOutcome.Restored, null, Ct);
        var after = (await world.CreateStore().EnumerateAsync(Ct)).Single();

        Assert.Equal(QuarantineRecordFlags.None, before.Flags);
        Assert.Equal([QuarantineItemState.InQuarantine, QuarantineItemState.Incomplete], before.Parts[0].Items.Select(i => i.State));
        Assert.Null(appended);
        Assert.Equal(QuarantineRecordFlags.None, after.Flags);
        Assert.Equal([QuarantineItemState.Restored, QuarantineItemState.Incomplete], after.Parts[0].Items.Select(i => i.State));
    }

    [Fact]
    public async Task UnreadableLine5Of10_Damaged_StatesFromTheOthers_LineLogged_AC18()
    {
        var world = new QuarantineWorld().WithRoot(CRoot);
        var op = world.NewOperationId();
        world.AddRecord(CRoot, op,
        [
            world.Header(op), world.Planned(1, @"C:\a.txt"), world.Planned(2, @"C:\b.txt"), world.Outcome(1, QuarantineOutcome.Moved),
            "\0\0garbage", world.Planned(3, @"C:\c.txt"), world.Outcome(2, QuarantineOutcome.Failed, "Busy"),
            world.Outcome(3, QuarantineOutcome.PendingReboot), world.Planned(4, @"C:\d.txt"), world.Outcome(4, QuarantineOutcome.Moved),
        ]);

        var record = (await world.CreateStore().EnumerateAsync(Ct)).Single();

        Assert.True(record.Flags.HasFlag(QuarantineRecordFlags.Damaged));
        Assert.Equal(
            [QuarantineItemState.InQuarantine, QuarantineItemState.Failed, QuarantineItemState.PendingReboot, QuarantineItemState.InQuarantine],
            record.Parts[0].Items.Select(i => i.State));
        Assert.Contains(world.Log.Warnings, w => w.Message.Contains("line(s) 5;", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NoHeader_ListedWithFlag()
    {
        var world = new QuarantineWorld().WithRoot(CRoot);
        var op = world.NewOperationId();
        world.AddRecord(CRoot, op, [world.Planned(1, @"C:\a.txt")]);

        var record = (await world.CreateStore().EnumerateAsync(Ct)).Single();

        Assert.True(record.Flags.HasFlag(QuarantineRecordFlags.NoHeader));
        Assert.Null(record.Header);
        Assert.Single(record.Parts[0].Items);
    }

    [Fact]
    public async Task RootsOfVolumesAndSettings_PartsGrouped_PreviousListed_MissingIgnored_AC24()
    {
        var world = new QuarantineWorld().WithRoot(CRoot).WithRoot(DRoot).WithRoot(@"C:\Data\Q").WithRoot(@"C:\Old1");
        world.SetQuarantine(@"C:\Data\Q", @"C:\Old1", @"C:\Old2");
        var x = world.NewOperationId();
        var old = world.NewOperationId();
        world.AddRecord(@"C:\Data\Q", x, [world.Header(x, name: "X"), world.Planned(1, @"C:\a.txt")]);
        world.AddRecord(DRoot, x, [world.Header(x, name: "X"), world.Planned(1, @"D:\b.txt")]);
        world.AddRecord(@"C:\Old1", old, [world.Header(old, name: "Old"), world.Planned(1, @"C:\c.txt")]);

        var records = await world.CreateStore().EnumerateAsync(Ct);

        var recordX = records.Single(r => r.OperationId == x);
        Assert.Equal([@"C:\", @"D:\"], recordX.Volumes.Order());
        Assert.Equal(2, recordX.Parts.Count);
        Assert.Equal("X", recordX.Header!.Info.Program.Name);
        Assert.Equal("Old", records.Single(r => r.OperationId == old).Header!.Info.Program.Name);
        Assert.Equal(2, records.Count);
        Assert.True(world.Mutations.IsEmpty);
    }

    [Fact]
    public async Task BadName_JunctionRecord_ProtectedPreviousFolders_NotListed_NothingReadInside_AC25_AC35()
    {
        var world = new QuarantineWorld().WithRoot(CRoot);
        var inWindows = world.NewOperationId();
        var inProfile = world.NewOperationId();
        world.AddRecord(@"C:\Windows", inWindows, [world.Header(inWindows), world.Planned(1, @"C:\a.txt")]);
        world.AddRecord(@"C:\Users\u", inProfile, [world.Header(inProfile), world.Planned(1, @"C:\b.txt")]);
        world.Fs.AddFile($@"{CRoot}\abc\manifest.jsonl", world.Header(inWindows) + "\n");
        world.Fs.AddJunction($@"{CRoot}\{inWindows:D}", $@"C:\Windows\{inWindows:D}");
        world.SetQuarantine(CRoot, @"C:\Windows", @"C:\Users\u");
        var recording = new RecordingFileSystem(world.Fs);
        var store = world.CreateStore(recording);

        var records = await store.EnumerateAsync(Ct);
        var report = await store.ReconcileAsync();

        Assert.Empty(records);
        Assert.Equal(0, report.Checked);
        Assert.False(recording.Touched(@"C:\Windows"));
        Assert.False(recording.Touched(@"C:\Users\u"));
        Assert.False(recording.Touched($@"{CRoot}\abc"));
        Assert.Contains(world.Log.Warnings, w => w.Message.Contains(@"folder C:\Windows from the settings is not allowed", StringComparison.Ordinal));
        Assert.Contains(world.Log.Warnings, w => w.Message.Contains(@"folder C:\Users\u from the settings is not allowed", StringComparison.Ordinal));
        Assert.True(world.Mutations.IsEmpty);
    }

    [Fact]
    public async Task Sizes_InQuarantinePlusPendingReboot_CountsByState_SlotsNotTouched_AC26()
    {
        var world = new QuarantineWorld().WithRoot(CRoot);
        var op = world.NewOperationId();
        world.AddRecord(CRoot, op,
        [
            world.Header(op), world.Planned(1, @"C:\a", 100), world.Planned(2, @"C:\b", 50), world.Planned(3, @"C:\c", 1000),
            world.Outcome(1, QuarantineOutcome.Moved), world.Outcome(2, QuarantineOutcome.PendingReboot), world.Outcome(3, QuarantineOutcome.Failed),
        ]);
        world.Fs.AddFile($@"{CRoot}\{op:D}\files\1", "x");
        var recording = new RecordingFileSystem(world.Fs);

        var record = (await world.CreateStore(recording).EnumerateAsync(Ct)).Single();

        Assert.Equal(150, record.TotalBytes);
        Assert.Equal(1, record.CountByState[QuarantineItemState.InQuarantine]);
        Assert.Equal(1, record.CountByState[QuarantineItemState.PendingReboot]);
        Assert.Equal(1, record.CountByState[QuarantineItemState.Failed]);
        Assert.False(recording.Touched($@"{CRoot}\{op:D}\files"));
    }

    [Fact]
    public async Task UnicodeQuotesBackslashesControls_RoundTrip()
    {
        var world = new QuarantineWorld();
        const string source = "D:\\Игры\\\"q\"\\tab\there\\bell\u0007\\emoji😀.txt";
        var session = world.CreateStore().OpenSession(Info("Программа \"X\""));
        var item = session.Plan(new QuarantinePlanRequest(QuarantineItemKind.File, source, QuarantineSlotKind.Files, 1)
        {
            ValueName = "v\\\"",
            Data = new Dictionary<string, string> { ["sid"] = "S-1-5-21\n" },
        }).Item!;

        var read = (await world.CreateStore().EnumerateAsync(Ct)).Single();

        Assert.Equal(2, world.Lines(item.ManifestPath).Length);
        var stored = read.Parts.Single().Items.Single();
        Assert.Equal(source, stored.Source);
        Assert.Equal("v\\\"", stored.ValueName);
        Assert.Equal("S-1-5-21\n", stored.Data["sid"]);
        Assert.Equal("Программа \"X\"", read.Header!.Info.Program.Name);
    }

    [Fact]
    public void UnpairedSurrogateInSource_Refused_NotAltered()
    {
        var world = new QuarantineWorld();
        var session = world.CreateStore().OpenSession(Info());

        var result = session.Plan(File("D:\\bad\uD800.txt"));

        Assert.Null(result.Item);
        Assert.Equal(QuarantineFailureKind.ManifestWriteFailed, result.Failure!.Kind);
    }
}

/// <summary>NFR-1, AC-27: 500 records with 50 000 items on the fake within 2 s.</summary>
[Collection(PerformanceCollection.Name)]
public sealed class QuarantineEnumerationPerformanceTests
{
    [Fact]
    public async Task FiveHundredRecords_FiftyThousandItems_UnderTwoSeconds_AC27()
    {
        var world = new QuarantineWorld().WithRoot(CRoot);
        for (var r = 0; r < 500; r++)
        {
            var op = world.NewOperationId();
            var text = new StringBuilder(world.Header(op)).Append('\n');
            for (var i = 1; i <= 100; i++)
            {
                text.Append(world.Planned(i, $@"C:\Users\u\AppData\Local\Vendor{r}\file{i}.dat", 1000)).Append('\n')
                    .Append(world.Outcome(i, QuarantineOutcome.Moved)).Append('\n');
            }

            world.Fs.AddFile($@"{CRoot}\{op:D}\manifest.jsonl", text.ToString());
        }

        var store = world.CreateStore();
        var watch = Stopwatch.StartNew();
        var records = await store.EnumerateAsync(TestContext.Current.CancellationToken);
        watch.Stop();

        Assert.Equal(500, records.Count);
        Assert.Equal(50_000, records.Sum(r => r.CountByState[QuarantineItemState.InQuarantine]));
        Assert.True(watch.Elapsed <= TimeSpan.FromSeconds(2), $"{watch.ElapsedMilliseconds} ms");
    }
}
