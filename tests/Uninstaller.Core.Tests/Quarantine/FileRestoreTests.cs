using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Tests.Removal;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Removal.RestoreFixture;

namespace Uninstaller.Core.Tests.Quarantine;

/// <summary>F-040 files, folders and links (FR-7, FR-10 – FR-12): fakes only (S-17).</summary>
public sealed class FileRestoreTests
{
    [Fact]
    public async Task Skip_OccupiedPath_ExistingFileUntouched_AC3()
    {
        var f = new RestoreFixture();
        var handle = f.File();
        f.Fs.AddFile(Config, "new");
        var outcome = Assert.Single((await f.Restore()).Items).Outcome;

        Assert.Equal(new RestoreOutcome(RestoreStatus.Conflict, "PathExists"), outcome);
        Assert.Equal("new"u8.ToArray(), f.Fs.ReadAllBytes(Config));
        Assert.True(f.Fs.Exists(handle.SlotPath!));
        Assert.Equal(QuarantineItemState.InQuarantine, Assert.Single(await f.Items()).State);
        Assert.Contains(f.World.Journal.Entries, e => e.Kind == JournalActionKind.Restored && e.Result == JournalResult.Skipped);
        Assert.Equal(0, f.Fs.CallCount(FakeFileSystemOperation.Move));
    }

    [Fact]
    public async Task KeepBoth_TakesSmallestFreeNumber_AC4()
    {
        var f = new RestoreFixture();
        f.File();
        f.Fs.AddFile(Config, "new").AddFile(App + @"\cfg (2).json", "two");
        var outcome = Assert.Single((await f.Restore(FileConflictPolicy.KeepBoth)).Items).Outcome;

        const string actual = App + @"\cfg (3).json";
        Assert.Equal(RestoreStatus.Renamed, outcome.Status);
        Assert.Equal(actual, outcome.ActualPath);
        Assert.Equal("old"u8.ToArray(), f.Fs.ReadAllBytes(actual));
        Assert.Equal("new"u8.ToArray(), f.Fs.ReadAllBytes(Config));
        Assert.Equal("two"u8.ToArray(), f.Fs.ReadAllBytes(App + @"\cfg (2).json"));
        Assert.Equal(actual, Assert.Single(await f.Items()).ActualPath);
        Assert.Contains(f.World.Journal.Entries, e => e.Data.GetValueOrDefault("actualPath") == actual);
    }

    [Fact]
    public async Task ExistingFolder_Skip_NothingInsideChanged_AC5()
    {
        var f = new RestoreFixture();
        var handle = f.File(Folder, QuarantineItemKind.Directory);
        f.Fs.AddFile(handle.SlotPath! + @"\data.bin", "old");
        f.Fs.AddFile(Folder + @"\data.bin", "reinstalled");
        var outcome = Assert.Single((await f.Restore()).Items).Outcome;

        Assert.Equal(RestoreStatus.Conflict, outcome.Status);
        Assert.Empty(f.World.MutationsUnder(Folder));
        Assert.Equal("reinstalled"u8.ToArray(), f.Fs.ReadAllBytes(Folder + @"\data.bin"));
        Assert.Single(f.Fs.EnumerateDirectory(Folder));
    }

    [Fact]
    public async Task TamperedSlots_RelativeEscapeAndAbsolute_CorruptWithoutRename_AC10()
    {
        var f = new RestoreFixture();
        var handle = f.File();
        var w = f.World;
        f.Fs.AddFile(@"C:\Windows\notepad.exe", "system");
        foreach (var line in new[]
        {
            w.Planned(2, App + @"\a.exe", slot: @"..\..\..\Windows\notepad.exe"), w.Outcome(2, QuarantineOutcome.Moved),
            w.Planned(3, App + @"\b.exe", slot: @"C:\Windows\notepad.exe"), w.Outcome(3, QuarantineOutcome.Moved),
        })
        {
            f.Fs.AppendLine(handle.ManifestPath, line);
        }

        var summary = await f.Restore(FileConflictPolicy.Skip, new RestoreId(handle.ManifestPath, 2), new RestoreId(handle.ManifestPath, 3));

        Assert.All(summary.Items, i => Assert.Equal(RestoreStatus.Corrupt, i.Outcome.Status));
        Assert.Equal(0, f.Fs.CallCount(FakeFileSystemOperation.Move));
        Assert.Equal("system"u8.ToArray(), f.Fs.ReadAllBytes(@"C:\Windows\notepad.exe"));
        Assert.False(f.Fs.Exists(App));
    }

    [Fact]
    public async Task InsideAnotherProgramsInstallFolder_RejectedS05_AC12()
    {
        const string plugins = @"C:\Program Files\App\plugins";
        var f = new RestoreFixture();
        var handle = f.File(plugins, QuarantineItemKind.Directory);
        f.Fs.AddDirectory(@"C:\Program Files\App");
        var other = new IndexedProgram(new ProgramId("reg:Other"), "Other", null, [new NormalizedPath(@"C:\", ["Program Files", "App"])],
            [], [], [], NameProfile.Create("Other", null, []));
        using var executor = f.Executor(null, [other]);
        var outcome = Assert.Single((await executor.RestoreAsync(new(f.Id), cancellationToken: Ct)).Items).Outcome;

        Assert.Equal(RestoreStatus.Rejected, outcome.Status);
        Assert.Equal(SafetyRuleId.S05, outcome.Rule);
        Assert.Empty(f.World.MutationsUnder(@"C:\Program Files\App"));
        Assert.True(f.Fs.Exists(handle.SlotPath!));
    }

    [Fact]
    public async Task NestedItems_ParentFirstRegardlessOfManifestOrder_AC18()
    {
        const string a = @"C:\Users\u\AppData\Local\A";
        var f = new RestoreFixture();
        var y = f.File(a + @"\sub\y");
        var x = f.File(a + @"\x");
        var folder = f.File(a, QuarantineItemKind.Directory);
        var summary = await f.Restore();

        Assert.Equal([folder.Number, x.Number, y.Number], summary.Items.Select(i => i.Id.Number));
        Assert.All(summary.Items, i => Assert.Equal(RestoreStatus.Restored, i.Outcome.Status));
        Assert.Equal("old"u8.ToArray(), f.Fs.ReadAllBytes(a + @"\sub\y"));
        Assert.True(f.Fs.GetEntry(a + @"\sub")!.IsDirectory);
    }

    [Fact]
    public async Task PartiallyMovedFolder_ItemsReturnNextToBusyFile_AC19()
    {
        const string app = @"C:\Program Files\Vendor";
        var f = new RestoreFixture();
        f.Fs.AddFile(app + @"\log.txt", "busy");
        f.File(app + @"\a.dll");
        var sub = f.File(app + @"\sub", QuarantineItemKind.Directory);
        f.Fs.AddFile(sub.SlotPath! + @"\b.dll", "old");
        var summary = await f.Restore();

        Assert.All(summary.Items, i => Assert.Equal(RestoreStatus.Restored, i.Outcome.Status));
        Assert.Equal("old"u8.ToArray(), f.Fs.ReadAllBytes(app + @"\a.dll"));
        Assert.Equal("old"u8.ToArray(), f.Fs.ReadAllBytes(app + @"\sub\b.dll"));
        Assert.Equal("busy"u8.ToArray(), f.Fs.ReadAllBytes(app + @"\log.txt"));
    }

    [Fact]
    public async Task VolumeIdDiffers_NothingCreated_AC20()
    {
        var f = new RestoreFixture();
        var handle = f.File(App + @"\keep");

        // Planned with a volume id of another volume ("0000000000000001"); the slot exists in this record.
        f.Fs.AppendLine(handle.ManifestPath, f.World.Planned(2, Config));
        f.Fs.AppendLine(handle.ManifestPath, f.World.Outcome(2, QuarantineOutcome.Moved));
        var slot = QuarantineLayout.Join(QuarantineLayout.RecordFolderOf(handle.ManifestPath), @"files\2");
        f.Fs.AddFile(slot, "old");
        var outcome = (await f.Restore(FileConflictPolicy.Skip, new RestoreId(handle.ManifestPath, 2))).Items.Single().Outcome;

        Assert.Equal(RestoreStatus.VolumeChanged, outcome.Status);
        Assert.False(f.Fs.Exists(App));
        Assert.True(f.Fs.Exists(slot));
    }

    [Theory]
    [InlineData(IoErrorKind.AccessDenied)]
    [InlineData(IoErrorKind.Busy)]
    public async Task RenameFails_ItemStaysInQuarantineAndCanBeRetried_AC24_AC25(IoErrorKind kind)
    {
        var f = new RestoreFixture();
        var handle = f.File();
        f.Fs.AddDirectory(App);
        if (kind == IoErrorKind.Busy)
        {
            f.Fs.MarkBusy(handle.SlotPath!);
        }
        else
        {
            f.Fs.InjectFault(FakeFileSystemOperation.Move, handle.SlotPath!, kind);
        }

        var outcome = Assert.Single((await f.Restore()).Items).Outcome;
        Assert.Equal(new RestoreOutcome(RestoreStatus.Failed, kind.ToString()), outcome);
        Assert.Equal(QuarantineItemState.InQuarantine, Assert.Single(await f.Items()).State);
        Assert.True(f.Fs.Exists(handle.SlotPath!));
        Assert.False(f.Fs.Exists(Config));

        if (kind == IoErrorKind.Busy)
        {
            f.Fs.ReleaseBusy(handle.SlotPath!);
        }

        Assert.Equal(RestoreStatus.Restored, Assert.Single((await f.Restore()).Items).Outcome.Status);
    }

    [Fact]
    public async Task LongAndTrailingDotNames_LiteralAndJunctionStaysLink_AC28()
    {
        var f = new RestoreFixture();
        var segment = new string('x', 125);
        var longPath = $@"C:\Users\u\AppData\Local\{segment}\{segment}\{segment}\f.txt";
        Assert.True(longPath.Length > 400);
        const string dotted = App + @"\name.";
        const string link = @"C:\Users\u\AppData\Local\Link";
        f.File(longPath);
        f.File(dotted);
        f.File(link, QuarantineItemKind.Link);
        var summary = await f.Restore();

        Assert.All(summary.Items, i => Assert.Equal(RestoreStatus.Restored, i.Outcome.Status));
        Assert.Equal("old"u8.ToArray(), f.Fs.ReadAllBytes(longPath));
        Assert.Equal("name.", f.Fs.GetQuarantineSource(dotted)!.Name);
        var junction = f.Fs.GetQuarantineSource(link)!;
        Assert.Equal(@"C:\Windows", junction.ReparsePoint!.Target);
        Assert.Empty(f.World.MutationsUnder(@"C:\Windows"));
    }

    [Fact]
    public async Task NamesThatRemovalAccepts_RestoreLiterally_R1_1()
    {
        var f = new RestoreFixture();
        const string percent = App + @"\100% done.png";
        const string tilde = App + @"\Cache~1\f.txt";
        const string newTilde = App + @"\Data~2024";
        f.Fs.AddDirectory(App + @"\Cache~1");
        f.File(percent);
        f.File(tilde);
        f.File(newTilde);
        var summary = await f.Restore();

        Assert.All(summary.Items, i => Assert.Equal(RestoreStatus.Restored, i.Outcome.Status));
        Assert.Equal("old"u8.ToArray(), f.Fs.ReadAllBytes(percent));
        Assert.Equal("old"u8.ToArray(), f.Fs.ReadAllBytes(tilde));
        Assert.Equal("Data~2024", f.Fs.GetQuarantineSource(newTilde)!.Name);
    }

    [Theory]
    [InlineData(App + @"\SET\f.txt")] // 8.3 alias without '~' of the existing "Settings"
    [InlineData(App + @"\%APPDATA%\f.txt")] // a '%' pair: an unexpanded variable for removal as well
    public async Task AliasOrVariableInDestination_RejectedS19_NothingCreated(string path)
    {
        var f = new RestoreFixture();
        f.Fs.AddDirectory(App + @"\Settings").AddShortName(App + @"\Settings", "SET");
        var handle = f.File(path);
        var outcome = Assert.Single((await f.Restore()).Items).Outcome;

        Assert.Equal(RestoreStatus.Rejected, outcome.Status);
        Assert.Equal(SafetyRuleId.S19, outcome.Rule);
        Assert.Empty(f.World.MutationsUnder(App));
        Assert.True(f.Fs.Exists(handle.SlotPath!));
    }

    private sealed class RejectingGuard(ISafetyGuard inner, string fragment) : ISafetyGuard
    {
        public SafetyVerdict Evaluate(FindingTarget target, SafetyContext context) => inner.Evaluate(target, context);
        public SafetyVerdict EvaluatePath(string path, PathInputKind inputKind, bool isDirectory, SafetyContext context) =>
            inner.EvaluatePath(path, inputKind, isDirectory, context);
        public SafetyVerdict EvaluateContainer(FileSystemTarget folder, SafetyContext context) => inner.EvaluateContainer(folder, context);
        public SafetyVerdict ValidateQuarantineFolder(string candidate) => inner.ValidateQuarantineFolder(candidate);
        public SafetyVerdict? FindSharedUse(NormalizedPath file, SafetyContext context, bool isRecheck) => inner.FindSharedUse(file, context, isRecheck);
        public SafetyVerdict Recheck(FindingTarget target, SafetyContext context) =>
            target is FileSystemTarget file && file.Path.Value.Contains(fragment, StringComparison.Ordinal)
                ? SafetyVerdict.Reject(SafetyRuleId.S03, SafetyReason.ProtectedFolder, file.Path.Value)
                : inner.Recheck(target, context);
    }

    [Fact]
    public async Task KeepBoth_NewNameRefusedByGuard_RejectedWithoutMove()
    {
        var f = new RestoreFixture();
        var handle = f.File();
        f.Fs.AddFile(Config, "new");
        var w = f.World;
        var store = new QuarantineStore(w.Fs, f.Registry, w.System.Environment, w.Settings, new RejectingGuard(f.Store.Guard, "(2)"),
            w.Journal, w.Clock, [], w.Log);
        using var executor = f.Executor(store);
        var outcome = Assert.Single((await executor.RestoreAsync(new(f.Id, Policy: FileConflictPolicy.KeepBoth), cancellationToken: Ct)).Items).Outcome;

        Assert.Equal(RestoreStatus.Rejected, outcome.Status);
        Assert.Equal(SafetyRuleId.S03, outcome.Rule);
        Assert.Equal(0, f.Fs.CallCount(FakeFileSystemOperation.Move));
        Assert.True(f.Fs.Exists(handle.SlotPath!));
    }

    [Fact]
    public async Task SlotOfOtherKindOrBehindLinkOrDuplicated_CorruptWithoutMove()
    {
        var f = new RestoreFixture();
        var directory = f.File(App + @"\a");
        f.Fs.ReplaceFileWithDirectory(directory.SlotPath!);
        var link = f.File(App + @"\b", QuarantineItemKind.Directory);
        f.Fs.ReplaceWithJunction(link.SlotPath!, App);
        var w = f.World;
        foreach (var line in new[]
        {
            w.Planned(4, App + @"\c", slot: @"files\9"), w.Outcome(4, QuarantineOutcome.Moved),
            w.Planned(5, App + @"\d", slot: @"files\9"), w.Outcome(5, QuarantineOutcome.Moved),
        })
        {
            f.Fs.AppendLine(directory.ManifestPath, line);
        }

        f.Fs.AddFile(QuarantineLayout.Join(QuarantineLayout.RecordFolderOf(directory.ManifestPath), @"files\9"), "old");
        var summary = await f.Restore();

        Assert.Equal(["WrongKind", "WrongKind", "InvalidSlot", "InvalidSlot"],
            summary.Items.OrderBy(i => i.Id.Number).Select(i => $"{i.Outcome.Reason}"));
        Assert.All(summary.Items, i => Assert.Equal(RestoreStatus.Corrupt, i.Outcome.Status));
        Assert.Equal(0, f.Fs.CallCount(FakeFileSystemOperation.Move));
    }

    [Fact]
    public async Task ProgramListUnavailable_FilesRefusedS05_RecordReasonRetryable_RegistryRestored()
    {
        var f = new RestoreFixture();
        var handle = f.File();
        f.Reg();
        using var executor = new RestoreExecutor(f.Store, [new FileRemovalHandler(), new RegistryRemovalHandler()], f.World.Journal,
            (_, _) => Task.FromResult<ForeignInstallIndex?>(null));
        var summary = await executor.RestoreAsync(new(f.Id), cancellationToken: Ct);

        Assert.Equal("ProgramListUnavailable", summary.RecordError);
        Assert.Equal(new RestoreOutcome(RestoreStatus.Rejected, "IndexUnavailable", Rule: SafetyRuleId.S05),
            summary.Items.Single(i => i.Id.Number == handle.Number).Outcome);
        Assert.Equal(1, summary.Counts[RestoreStatus.Restored]);
        Assert.True(f.Fs.Exists(handle.SlotPath!));
    }
}
