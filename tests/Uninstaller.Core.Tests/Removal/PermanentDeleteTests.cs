using System.Collections.Immutable;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Tests.Quarantine;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Removal.RemovalFixture;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>F-055: threshold, consent and the permanent deletion of files. Fakes only (S-17): nothing real is deleted.</summary>
public sealed class PermanentDeleteTests
{
    private const long Limit = 5;
    private const string Data = App + @"\Data";
    private readonly RemovalFixture _f = new();

    private Finding Sized(string path, long? size, bool folder = false) => _f.File(path, folder).WithSize(size);

    private static ImmutableArray<Finding> Sel(params Finding[] items) => [.. items];

    private PermanentDeleteConsent Consent(ImmutableArray<Finding> selected, long limit = Limit) =>
        PermanentDeleteGate.TryConsent(selected, PermanentDeleteGate.Assess(selected, limit), true, PermanentDeleteGate.CaptureIdentities(selected, _f.Fs))!;

    private RemovalPlan Permanent(ImmutableArray<Finding> selected) =>
        new(_f.Targets, selected, QuarantineMode.PermanentByUserChoice) { Consent = Consent(selected) };

    private Task<RemovalSummary> Exec(RemovalPlan plan, CancellationToken? token = null) =>
        _f.Executor().ExecuteAsync(plan, _f.Index, cancellationToken: token ?? Ct);

    private async Task<IReadOnlyList<QuarantineItem>> Items()
    {
        var records = await _f.World.CreateStore().EnumerateAsync(Ct);
        return [.. records.SelectMany(r => r.Parts).SelectMany(p => p.Items)];
    }

    // ---- AC-1: the estimate ----

    [Theory]
    [InlineData(Limit, false)]
    [InlineData(Limit - 1, false)]
    [InlineData(Limit + 1, true)]
    public void AC1_OnlyASumStrictlyAboveTheThreshold_Exceeds(long known, bool exceeds)
    {
        var assessment = PermanentDeleteGate.Assess(Sel(Sized(App + @"\a", known)), Limit);

        Assert.Equal(exceeds, assessment.Exceeds);
        Assert.Equal(known, assessment.KnownBytes);
        Assert.Equal(exceeds, PermanentDeleteGate.TryConsent(Sel(Sized(App + @"\a", known)), assessment, true) is not null);
    }

    [Fact]
    public void AC1_NestedIsNotDoubled_UnknownSizeCountsKnownChildren_Incomplete()
    {
        var folder = Sized(Data, 100, folder: true);
        var inside = Sized(Data + @"\a", 60);
        var known = PermanentDeleteGate.Assess(Sel(folder, inside, Sized(Data + @"\a", 60)), Limit);
        Assert.Equal(100, known.KnownBytes);
        Assert.False(known.IsIncomplete);

        var unknownFolder = Sized(Data, null, folder: true);
        var partial = PermanentDeleteGate.Assess(Sel(unknownFolder, inside, Sized(Data + @"\b", null), Sized(Data + @"\c", 7)), Limit);
        Assert.Equal(67, partial.KnownBytes);
        Assert.True(partial.IsIncomplete);
    }

    [Fact]
    public void AC1_NonFileAndNotSelectableRowsAreNotCounted()
    {
        var value = _f.Reg(Run, "App").WithSize(1000);
        var blocked = Sized(App + @"\x", 1000).WithSkipReason(SkipReason.Create(SkipReasonKind.VolumeNotSupported));

        Assert.Equal(0, PermanentDeleteGate.Assess(Sel(value, blocked, _f.Find(new ServiceTarget("svc")).WithSize(500)), Limit).KnownBytes);
    }

    // ---- AC-2: consent ----

    [Fact]
    public void AC2_NoConsentWithoutExcessOrWithoutTheExplicitAnswer()
    {
        var small = Sel(Sized(App + @"\a", 1));
        var big = Sel(Sized(App + @"\a", 10));

        Assert.Null(PermanentDeleteGate.TryConsent(small, PermanentDeleteGate.Assess(small, Limit), true));
        Assert.Null(PermanentDeleteGate.TryConsent(big, PermanentDeleteGate.Assess(big, Limit), false));
        Assert.Null(PermanentDeleteGate.TryConsent(big, PermanentDeleteGate.Assess(small, Limit), true));
    }

    [Fact]
    public async Task AC2_ConsentOfAnotherSelection_OrReused_ExecutesNothing()
    {
        _f.Fs.AddFile(App + @"\a", "1234567").AddFile(App + @"\b", "1234567");
        var first = Sel(Sized(App + @"\a", 7));
        var other = Sel(Sized(App + @"\b", 7));
        var consent = Consent(first);

        var foreign = await Exec(new(_f.Targets, other, QuarantineMode.PermanentByUserChoice) { Consent = consent });
        Assert.Equal("UnsupportedMode", foreign.FailureCode);

        var ok = await Exec(new(_f.Targets, first, QuarantineMode.PermanentByUserChoice) { Consent = consent });
        Assert.Equal(RemovalStatus.DeletedPermanently, Assert.Single(ok.Items).Status);

        _f.Fs.AddFile(App + @"\a", "1234567");
        var again = await Exec(new(_f.Targets, first, QuarantineMode.PermanentByUserChoice) { Consent = consent });
        Assert.Equal("UnsupportedMode", again.FailureCode);
        Assert.True(_f.Fs.Exists(App + @"\a"));
        Assert.True(_f.Fs.Exists(App + @"\b"));
    }

    // ---- P-77: the file quarantine switched off ----

    private PermanentDeleteConsent? OffConsent(ImmutableArray<Finding> selected) => PermanentDeleteGate.TryConsent(selected,
        PermanentDeleteGate.Assess(selected, Limit, quarantineDisabled: true), true,
        PermanentDeleteGate.CaptureIdentities(selected, _f.Fs, withFolders: true));

    [Fact]
    public void P77_ConsentNeedsSomethingSelected_NotTheSize()
    {
        Assert.NotNull(OffConsent(Sel(Sized(App + @"\a", null))));
        Assert.NotNull(OffConsent(Sel(Sized(Data, null, folder: true))));
        Assert.NotNull(OffConsent(Sel(_f.Reg(Run, "App"))));
        Assert.Null(OffConsent([]));
    }

    [Fact]
    public async Task P77_ConsentBelowTheThreshold_DeletesOnce_ButNotAChangedSelection()
    {
        _f.Fs.AddFile(App + @"\a", "1").AddFile(App + @"\b", "1");
        var first = Sel(Sized(App + @"\a", 1));
        var changed = first.Add(Sized(App + @"\b", 1));
        var consent = OffConsent(first)!;

        var refused = await Exec(new(_f.Targets, changed, QuarantineMode.PermanentByUserChoice) { Consent = consent });
        Assert.Equal("UnsupportedMode", refused.FailureCode);
        Assert.True(_f.Fs.Exists(App + @"\a"));
        Assert.True(_f.Fs.Exists(App + @"\b"));

        var ok = await Exec(new(_f.Targets, first, QuarantineMode.PermanentByUserChoice) { Consent = consent });
        Assert.Equal(RemovalStatus.DeletedPermanently, Assert.Single(ok.Items).Status);
        Assert.False(_f.Fs.Exists(App + @"\a"));
    }

    private Finding Folder()
    {
        _f.Fs.AddFile(Data + @"\b", "1").AddFile(Data + @"\sub\c", "1");
        return Whole(Sized(Data, 2, folder: true));
    }

    private Task<RemovalSummary> ExecOff(ImmutableArray<Finding> selected, PermanentDeleteConsent consent, CancellationToken? token = null) =>
        Exec(new(_f.Targets, selected, QuarantineMode.PermanentByUserChoice) { Consent = consent }, token);

    private async Task<bool> InSlot(string source) => (await Items()).Any(i => i.Source == source && i.State == QuarantineItemState.InQuarantine);

    [Fact]
    public async Task BUG07701_StoppedWithQuarantineOff_SaysHowMuchStayedAndOfWhichOperation()
    {
        _f.Fs.AddFile(App + @"\a", "123").AddFile(App + @"\b", "45");
        var selected = Sel(Sized(App + @"\a", 3), Sized(App + @"\b", 2));
        var consent = OffConsent(selected)!;
        using var cancel = new CancellationTokenSource();
        _f.Fs.OnOperation = (operation, _) =>
        {
            if (operation == Uninstaller.Testing.Fakes.FakeFileSystemOperation.Move)
            {
                cancel.Cancel();
            }
        };

        var result = await ExecOff(selected, consent, cancel.Token);

        Assert.True(result.Cancelled);
        Assert.Equal((1, 3L), (result.KeptInQuarantine, result.KeptBytes));
        Assert.Equal((await Items()).Select(i => i.OperationId).Distinct(), result.KeptOperations);
    }

    [Fact]
    public async Task BUG07701_StoppedInsideAFolder_NothingThatWasMovedIsErased()
    {
        _f.Fs.AddFile(Data + @"\b", "1").AddFile(Data + @"\c", "1");
        var folder = Sized(Data, 2, folder: true).WithContents(ContentPlan.Create(ContentMode.ElementWise, [], [], true)
            .WithIncluded([_f.File(Data + @"\b").Target, _f.File(Data + @"\c").Target]));
        var selected = Sel(folder);
        var consent = OffConsent(selected)!;
        using var cancel = new CancellationTokenSource();
        _f.Fs.OnOperation = (operation, _) =>
        {
            if (operation == Uninstaller.Testing.Fakes.FakeFileSystemOperation.Move)
            {
                cancel.Cancel();
            }
        };

        var result = await ExecOff(selected, consent, cancel.Token);

        Assert.Equal(RemovalItemResult.StoppedPartly, Assert.Single(result.Items).ReasonCode);
        Assert.Equal((0L, 1), (result.ErasedBytes, result.KeptInQuarantine));
        Assert.Equal(QuarantineItemState.InQuarantine, Assert.Single(await Items()).State);
    }

    [Fact]
    public async Task P77_OnlyAFolder_IsMovedThenErased()
    {
        var selected = Sel(Folder());

        var result = await ExecOff(selected, OffConsent(selected)!);

        Assert.Equal(RemovalStatus.DeletedPermanently, Assert.Single(result.Items).Status);
        Assert.Equal(0, result.KeptInQuarantine);
        Assert.False(_f.Fs.Exists(Data));
        Assert.DoesNotContain(await Items(), i => i.State == QuarantineItemState.InQuarantine);
    }

    [Fact]
    public async Task P77_FolderAndRegistry_TheCopyIsErasedToo_AnOldRecordSurvives()
    {
        _f.Fs.AddFile(App + @"\old", "1");
        await _f.Execute(Sized(App + @"\old", 1)); // an earlier removal, in quarantine
        _f.Registry.AddKey(Cu, View, Key).AddValue(Cu, View, Run, "App", RegistryValue.String(Exe));
        _f.Fs.AddFile(App + @"\a", "1");
        var selected = Sel(Sized(App + @"\a", 1), Folder(), _f.Reg(Run, "App"));

        var result = await ExecOff(selected, OffConsent(selected)!);

        Assert.All(result.Items, i => Assert.Equal(RemovalStatus.DeletedPermanently, i.Status));
        Assert.DoesNotContain(await Items(), i => i.Kind == QuarantineItemKind.RegistryValue && i.State == QuarantineItemState.InQuarantine);
        Assert.Equal(0, result.KeptInQuarantine);
        Assert.True(await InSlot(App + @"\old"));
    }

    [Fact]
    public async Task P77_AFileThatAppearedAfterTheConsent_KeepsTheFolderInQuarantine()
    {
        var selected = Sel(Folder());
        var consent = OffConsent(selected)!;
        _f.Fs.AddFile(Data + @"\new", "");

        var result = await ExecOff(selected, consent);

        Assert.Equal(RemovalStatus.Quarantined, Assert.Single(result.Items).Status);
        Assert.Equal(1, result.KeptInQuarantine);
        Assert.True(await InSlot(Data));
    }

    [Fact]
    public async Task P77_ErasingFails_TheItemStaysInQuarantineAndIsReported()
    {
        var selected = Sel(Folder());
        var consent = OffConsent(selected)!;
        _f.Fs.OnOperation = (op, path) =>
        {
            if (op == FakeFileSystemOperation.DeleteFile)
            {
                throw new SystemIoException(IoErrorKind.Busy, path, "busy");
            }
        };

        var result = await ExecOff(selected, consent);

        Assert.Equal(RemovalStatus.Quarantined, Assert.Single(result.Items).Status);
        Assert.Equal(1, result.KeptInQuarantine);
        Assert.True(await InSlot(Data));
    }

    [Fact]
    public async Task P77_CancelledHalfway_NothingIsErased()
    {
        _f.Fs.AddFile(App + @"\a", "1").AddFile(App + @"\z", "1");
        var selected = Sel(Sized(App + @"\a", 1), Sized(App + @"\z", 1));
        var consent = OffConsent(selected)!;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _f.Fs.OnOperation = (op, _) =>
        {
            if (op == FakeFileSystemOperation.Move)
            {
                cancel.Cancel();
            }
        };

        var result = await ExecOff(selected, consent, cancel.Token);

        Assert.True(result.Cancelled);
        Assert.Equal(1, result.KeptInQuarantine);
        Assert.True(await InSlot(App + @"\a"));
        Assert.True(_f.Fs.Exists(App + @"\z"));
    }

    [Fact]
    public async Task P77_NoConsent_NothingIsMovedOrErased()
    {
        var selected = Sel(Folder());

        var result = await Exec(new(_f.Targets, selected, QuarantineMode.PermanentByUserChoice));

        Assert.Equal("UnsupportedMode", result.FailureCode);
        Assert.True(_f.Fs.Exists(Data + @"\b"));
    }

    [Fact]
    public async Task P77_JournalCannotRecordThePurge_NothingMoreIsErased()
    {
        _f.Fs.AddFile(App + @"\a", "1").AddFile(App + @"\z", "1");
        var selected = Sel(Sized(App + @"\a", 1), Sized(App + @"\z", 1));
        var consent = OffConsent(selected)!;
        _f.World.Journal.FailOn = JournalActionKind.PurgedFromQuarantine;

        var result = await ExecOff(selected, consent);

        Assert.Equal([RemovalStatus.DeletedPermanently, RemovalStatus.Quarantined], result.Items.Select(i => i.Status));
        Assert.Equal(1, result.KeptInQuarantine);
        Assert.True(await InSlot(App + @"\z"));
    }

    [Fact]
    public async Task P77_APartlyDeletedRegistryKey_KeepsItsCopy()
    {
        var store = _f.World.CreateStore();
        var session = store.OpenSession(QuarantineWorld.Info());
        var item = session.Plan(new QuarantinePlanRequest(QuarantineItemKind.RegistryKey, @"HKCU\Software\X", QuarantineSlotKind.Registry, 1)).Item!;
        _f.Fs.AddFile(item.SlotPath!, "reg");
        Assert.Null(session.Complete(item, QuarantineOutcome.PartiallyDeleted, "Interrupted"));
        session.End();

        var result = await OwnRunErasure.RunAsync(_f.Fs, store,
            new Dictionary<RemovalTarget, Guid> { [_f.Targets.Primary] = session.OperationId },
            new Dictionary<string, FileObjectIdentity>(), [], true, new ListLogger<RemovalExecutor>(), Ct);

        Assert.Equal(1, result.Erasure.Values.Sum(e => e.Kept));
        Assert.True(_f.Fs.Exists(item.SlotPath!));
    }

    [Fact]
    public async Task P77_NoRecordedContent_TheFolderStays_TheRegistryCopyGoes()
    {
        _f.Registry.AddKey(Cu, View, Key).AddValue(Cu, View, Run, "App", RegistryValue.String(Exe));
        var selected = Sel(Folder(), _f.Reg(Run, "App"));
        var consent = PermanentDeleteGate.TryConsent(selected, PermanentDeleteGate.Assess(selected, Limit, quarantineDisabled: true), true)!;

        var result = await ExecOff(selected, consent);

        Assert.Equal([RemovalStatus.Quarantined, RemovalStatus.DeletedPermanently],
            result.Items.OrderBy(i => i.Finding.Target is FileSystemTarget ? 0 : 1).Select(i => i.Status));
        Assert.Equal(1, result.KeptInQuarantine);
        Assert.True(await InSlot(Data));
    }

    [Fact]
    public async Task P77_AJunctionInTheFolder_OnlyTheLinkIsErased()
    {
        const string Windows = @"C:\Windows";
        _f.Fs.AddFile(Windows + @"\kernel.dll", "k").AddFile(Data + @"\b", "1").AddJunction(Data + @"\link", Windows);
        var selected = Sel(Whole(Sized(Data, 1, folder: true)));

        var result = await ExecOff(selected, OffConsent(selected)!);

        Assert.Equal(RemovalStatus.DeletedPermanently, Assert.Single(result.Items).Status);
        Assert.False(_f.Fs.Exists(Data));
        Assert.True(_f.Fs.Exists(Windows + @"\kernel.dll"));
    }

    [Fact]
    public async Task P77_ElementWise_TheExcludedForeignElementStays()
    {
        const string Shared = App + @"\shared.dll";
        _f.Fs.AddFile(Shared, "s").AddFile(App + @"\own.txt", "1");
        _f.Registry.AddValue(Core.Abstractions.RegistryHive.LocalMachine, View,
            @"Software\Microsoft\Windows\CurrentVersion\SharedDLLs", Shared, RegistryValue.DWord(2));
        var selected = Sel(await _f.Scan(_f.File(App, true)));

        var result = await ExecOff(selected, OffConsent(selected)!);

        Assert.Equal(0, result.KeptInQuarantine);
        Assert.True(_f.Fs.Exists(Shared));
        Assert.False(_f.Fs.Exists(App + @"\own.txt"));
    }

    private async Task<(RemovalTarget Owner, Guid Operation, RemovalItemResult[] Results)> Moved(params Finding[] items)
    {
        var summary = await _f.Execute(items);
        var operation = (await Items()).Select(i => i.OperationId).Distinct().Single();
        return (_f.Targets.Primary, operation, [.. summary.Items]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task P77_AnUnreadableRecordOrPart_IsNeverReportedAsDeleted(bool onlyFilePartReadable)
    {
        _f.Registry.AddKey(Cu, View, Key).AddValue(Cu, View, Run, "App", RegistryValue.String(Exe));
        _f.Fs.AddFile(App + @"\a", "1");
        var moved = await Moved(Sized(App + @"\a", 1), _f.Reg(Run, "App"));
        var real = _f.World.CreateStore();
        var records = await real.EnumerateAsync(Ct);
        if (onlyFilePartReadable) // the part with the registry copy is not read
        {
            records = [.. records.Select(r => r with
            {
                Parts = [.. r.Parts.Select(p => p with { Items = [.. p.Items.Where(i => i.Kind == QuarantineItemKind.File)] })],
            })];
        }
        else
        {
            records = [];
        }

        var store = NSubstitute.Substitute.For<IQuarantineStore>();
        NSubstitute.SubstituteExtensions.Returns(store.EnumerateAsync(NSubstitute.Arg.Any<CancellationToken>()), Task.FromResult(records));

        var result = await OwnRunErasure.RunAsync(_f.Fs, store, new Dictionary<RemovalTarget, Guid> { [moved.Owner] = moved.Operation },
            new Dictionary<string, FileObjectIdentity>(), moved.Results, true, new ListLogger<RemovalExecutor>(), Ct);

        Assert.All(result.Items, i => Assert.Equal(RemovalStatus.Quarantined, i.Status));
        Assert.Equal(2, result.Erasure.Values.Sum(e => e.Kept));
    }

    private async Task<(int Reads, List<RemovalProgress> Erasing)> ErasePerFile(int count)
    {
        var f = new RemovalFixture();
        var findings = Enumerable.Range(0, count).Select(i => App + @"\f" + i).ToArray();
        foreach (var path in findings)
        {
            f.Fs.AddFile(path, "1");
        }

        ImmutableArray<Finding> selected = [.. findings.Select(p => f.File(p).WithSize(1))];
        var consent = PermanentDeleteGate.TryConsent(selected, PermanentDeleteGate.Assess(selected, Limit, quarantineDisabled: true), true,
            PermanentDeleteGate.CaptureIdentities(selected, f.Fs, withFolders: true))!;
        var reads = 0;
        var erasing = false;
        var progress = new List<RemovalProgress>();
        f.Fs.OnOperation = (op, path) =>
        {
            // Counted from the first erased slot on.
            erasing |= op == FakeFileSystemOperation.DeleteFile;
            if (erasing && op == FakeFileSystemOperation.ReadAllBytes && path.EndsWith("manifest.jsonl", StringComparison.OrdinalIgnoreCase))
            {
                reads++;
            }
        };

        var result = await f.Executor().ExecuteAsync(new(f.Targets, selected, QuarantineMode.PermanentByUserChoice) { Consent = consent },
            f.Index, new Uninstaller.Core.Tests.Uninstall.WorkflowFixture.SyncProgress<RemovalProgress>(p =>
            {
                if (p.Erasing)
                {
                    progress.Add(p);
                }
            }), Ct);

        Assert.All(result.Items, i => Assert.Equal(RemovalStatus.DeletedPermanently, i.Status));
        return (reads, progress);
    }

    [Fact]
    public async Task P77_ErasingReadsTheManifestNotOncePerItem_AndReportsProgress()
    {
        var few = await ErasePerFile(3);
        var many = await ErasePerFile(12);

        Assert.Equal(few.Reads, many.Reads);
        Assert.Equal(Enumerable.Range(1, 12), many.Erasing.Select(p => p.Current));
        Assert.All(many.Erasing, p => Assert.Equal(12, p.Total));
    }

    // ---- AC-3: file, registry, busy file ----

    [Fact]
    public async Task AC3_FileDeletedPermanently_RegistryExported_DecisionIntentAndResultRecorded()
    {
        _f.Fs.AddFile(App + @"\a", "1234567");
        _f.Registry.AddKey(Cu, View, Key).AddValue(Cu, View, Run, "App", RegistryValue.String(Exe));
        var file = Sized(App + @"\a", 7);
        var value = _f.Reg(Run, "App");

        var result = await Exec(Permanent(Sel(file, value)));

        Assert.Equal([RemovalStatus.DeletedPermanently, RemovalStatus.Quarantined], result.Items.Select(i => i.Status));
        Assert.Equal(7, result.Total.MovedBytes);
        Assert.False(_f.Fs.Exists(App + @"\a"));
        Assert.Contains(_f.World.Mutations.All, m => m.Target.EndsWith(".reg", StringComparison.Ordinal) && m.Kind == MutationKind.WriteFileAtomic);
        var journal = _f.World.Journal.Entries.Select(e => e.Kind).ToList();
        Assert.True(journal.IndexOf(JournalActionKind.PermanentDeleteChosen) < journal.IndexOf(JournalActionKind.RemovalPlanned));
        Assert.Contains(await Items(), i => i.Source == App + @"\a" && i.State == QuarantineItemState.DeletedPermanently && i.Slot is null);
        Assert.Contains(await Items(), i => i.Kind == QuarantineItemKind.RegistryValue);
    }

    [Fact]
    public async Task AC3_BusyFile_GoesToTheRebootQuarantineOfF053_NotDeleted()
    {
        const string busy = App + @"\busy.dll";
        _f.Fs.AddFile(busy, "1234567").MarkBusy(busy);
        for (var dir = Path.GetDirectoryName(busy); dir is { Length: > 3 }; dir = Path.GetDirectoryName(dir))
        {
            _f.Fs.SetProtected(dir);
        }

        var renames = new FakePendingFileRenames(_f.Registry);
        var queue = new PendingRenameQueue(_f.Registry);
        var executor = new RemovalExecutor(_f.Fs, _f.Registry, _f.World.System.Environment, _f.Normalizer, _f.Guard, _f.World.CreateStore(),
            _f.World.Journal, [new FileRemovalHandler()], new ListLogger<RemovalExecutor>(),
            new PendingRebootQuarantine(renames, queue, _f.Fs, _f.World.System.Environment));

        var result = await executor.ExecuteAsync(Permanent(Sel(Sized(busy, 7))), _f.Index, cancellationToken: Ct);

        Assert.Equal(RemovalStatus.PendingReboot, Assert.Single(result.Items).Status);
        Assert.True(_f.Fs.Exists(busy));
        Assert.Contains(await Items(), i => i.Source == busy && PendingMarker.IsMarked(i) && i.Slot is not null);
        Assert.DoesNotContain(_f.World.Mutations.All, m => m.Kind == MutationKind.DeleteFile && m.Target == busy && m.Failure is null);
    }

    // ---- AC-4: protections ----

    [Fact]
    public async Task AC4_Link_IsDeletedAsALink_TargetStaysIntact()
    {
        const string target = @"C:\Windows\target.dll";
        _f.Fs.AddFile(target, "windows").AddFile(App + @"\a", "1234567").AddSymbolicLink(App + @"\link", target, isDirectory: false);

        var result = await Exec(Permanent(Sel(Sized(App + @"\a", 7), Sized(App + @"\link", 0))));

        Assert.Equal([RemovalStatus.DeletedPermanently, RemovalStatus.DeletedPermanently], result.Items.Select(i => i.Status));
        Assert.False(_f.Fs.Exists(App + @"\link"));
        Assert.True(_f.Fs.Exists(target));
        Assert.Empty(_f.World.MutationsUnder(@"C:\Windows"));
    }

    [Fact]
    public async Task AC4_NetworkVolume_Skipped_FileStays()
    {
        _f.World.System.Environment.AddVolume(@"E:\", VolumeKind.Network, "NTFS");
        _f.Fs.AddFile(@"E:\app\x", "1234567");

        var result = await Exec(Permanent(Sel(Sized(@"E:\app\x", 7))));

        Assert.Equal("UnsupportedVolume", Assert.Single(result.Items).ReasonCode);
        Assert.True(_f.Fs.Exists(@"E:\app\x"));
    }

    [Fact]
    public async Task AC4_IntentCannotBeWritten_NothingIsDeleted()
    {
        _f.Fs.AddFile(App + @"\a", "1234567");
        _f.Fs.OnOperation = (op, path) =>
        {
            if (op == FakeFileSystemOperation.AppendLine && path.EndsWith("manifest.jsonl", StringComparison.OrdinalIgnoreCase))
            {
                _f.Fs.InjectFault(op, path, IoErrorKind.DiskFull, 1000);
            }
        };

        var result = await Exec(Permanent(Sel(Sized(App + @"\a", 7))));

        Assert.NotEqual(RemovalStatus.DeletedPermanently, Assert.Single(result.Items).Status);
        Assert.True(_f.Fs.Exists(App + @"\a"));
        Assert.Equal(0, _f.Fs.CallCount(FakeFileSystemOperation.DeleteFile));
    }

    [Fact]
    public async Task AC4_QuarantineSession_RefusesToDelete()
    {
        _f.Fs.AddFile(App + @"\a", "1234567");
        var session = _f.World.CreateStore().OpenSession(QuarantineWorld.Info());

        Assert.Throws<InvalidOperationException>(() => session.DeleteChecked(App + @"\a", QuarantineItemKind.File, 7, _f.Fs.GetQuarantineSourceIdentity(App + @"\a")!));
        Assert.True(_f.Fs.Exists(App + @"\a"));
    }

    // ---- S1-1 / R1-1: only what the user consented to (the identity recorded at the consent) is deleted ----

    [Fact]
    public async Task S11_FolderIsNeverDeletedPermanently_GoesToQuarantine_NewFileInsideStaysRestorable()
    {
        _f.Fs.AddFile(Data + @"\a", "123").AddFile(Data + @"\b", "4567");
        var folder = await _f.Scan(_f.File(Data, folder: true));
        var plan = Permanent(Sel(folder));
        _f.Fs.AddFile(Data + @"\late.dll", "");

        var result = await Exec(plan);

        Assert.DoesNotContain(result.Items, i => i.Status == RemovalStatus.DeletedPermanently);
        Assert.Equal(0, _f.Fs.CallCount(FakeFileSystemOperation.DeleteFile));
        Assert.DoesNotContain(await Items(), i => i.State == QuarantineItemState.DeletedPermanently);
    }

    // P-40 safety-1 T-3: the dialog promises "folders go to quarantine" - a file found separately INSIDE a selected folder too.
    [Fact]
    public async Task T3_FileInsideASelectedFolder_InPermanentMode_IsQuarantinedNotDeleted()
    {
        _f.Fs.AddFile(Data + @"\a", "123").AddFile(Data + @"\b", "4567");
        var folder = await _f.Scan(_f.File(Data, folder: true));
        var inner = Sized(Data + @"\a", 3);
        var plan = Permanent(Sel(folder, inner));

        var result = await Exec(plan);

        Assert.DoesNotContain(result.Items, i => i.Status == RemovalStatus.DeletedPermanently);
        Assert.Equal(0, _f.Fs.CallCount(FakeFileSystemOperation.DeleteFile));
        Assert.DoesNotContain(await Items(), i => i.State == QuarantineItemState.DeletedPermanently);
    }

    // P-40 safety-1 T-1: without the explicit consent (quarantine mode: the answer was "quarantine", none or a closed dialog)
    // a selection above the threshold still goes to quarantine and nothing is deleted permanently.
    [Fact]
    public async Task T1_QuarantineMode_AboveTheThreshold_DeletesNothingPermanently()
    {
        _f.Fs.AddFile(App + @"\a", "1234567");
        var selected = Sel(Sized(App + @"\a", Limit + 10));

        var result = await Exec(new(_f.Targets, selected, QuarantineMode.Quarantine));

        Assert.Equal(RemovalStatus.Quarantined, Assert.Single(result.Items).Status);
        Assert.Equal(0, _f.Fs.CallCount(FakeFileSystemOperation.DeleteFile));
    }

    [Fact]
    public async Task S11_FileReplacedAfterTheConsent_IsSkipped_ReplacementIntact()
    {
        _f.Fs.AddFile(App + @"\a", "1234567");
        var plan = Permanent(Sel(Sized(App + @"\a", 7)));
        _f.Fs.DeleteFile(App + @"\a");
        _f.Fs.AddFile(App + @"\a", "other-content");

        var result = await Exec(plan);

        Assert.Equal("ObjectChanged", Assert.Single(result.Items).ReasonCode);
        Assert.True(_f.Fs.Exists(App + @"\a"));
        Assert.Equal(0, _f.Fs.CallCount(FakeFileSystemOperation.DeleteFile) - 1); // only the test's own deletion
    }

    [Fact]
    public async Task S11_FileWithoutARecordedIdentity_GoesToQuarantine_NotDeleted()
    {
        _f.Fs.AddFile(App + @"\a", "1234567");
        var selected = Sel(Sized(App + @"\a", 7));
        var consent = PermanentDeleteGate.TryConsent(selected, PermanentDeleteGate.Assess(selected, Limit), true)!;

        var result = await Exec(new(_f.Targets, selected, QuarantineMode.PermanentByUserChoice) { Consent = consent });

        Assert.Equal(RemovalStatus.Quarantined, Assert.Single(result.Items).Status);
        Assert.Equal(0, _f.Fs.CallCount(FakeFileSystemOperation.DeleteFile));
    }

    [Fact]
    public async Task S11_JunctionInsideAFolder_FolderGoesToQuarantine_WindowsUntouched()
    {
        _f.Fs.AddFile(@"C:\Windows\w.dll", "w").AddFile(Data + @"\a", "1234567").AddJunction(Data + @"\j", @"C:\Windows");
        var folder = await _f.Scan(_f.File(Data, folder: true));

        var result = await Exec(Permanent(Sel(folder)));

        Assert.DoesNotContain(result.Items, i => i.Status == RemovalStatus.DeletedPermanently);
        Assert.True(_f.Fs.Exists(@"C:\Windows\w.dll"));
        Assert.Empty(_f.World.MutationsUnder(@"C:\Windows"));
    }

    [Fact]
    public async Task S11_ForeignRootFile_IsRefusedByTheGuard_NotDeleted()
    {
        var rival = new IndexedProgram(new("rival"), "Rival Tool", null, [_f.Normalizer.Normalize(App, PathInputKind.Literal).Value!],
            [], [], [], NameProfile.Create("Rival Tool", null, []));
        _f.Fs.AddFile(App + @"\foreign.dll", "1234567");
        var index = new ForeignInstallIndex(_f.Targets, 1, [rival], PathTrie.Build([rival]), []);

        var result = await _f.Executor().ExecuteAsync(Permanent(Sel(Sized(App + @"\foreign.dll", 7))), index, cancellationToken: Ct);

        Assert.NotEqual(RemovalStatus.DeletedPermanently, Assert.Single(result.Items).Status);
        Assert.True(_f.Fs.Exists(App + @"\foreign.dll"));
    }

    [Fact]
    public async Task S18_JournalUnavailable_NothingIsDeleted()
    {
        _f.Fs.AddFile(App + @"\a", "1234567");
        var plan = Permanent(Sel(Sized(App + @"\a", 7)));
        _f.World.Journal.Fail = true;

        var result = await Exec(plan);

        Assert.NotEqual(RemovalStatus.DeletedPermanently, Assert.Single(result.Items).Status);
        Assert.True(_f.Fs.Exists(App + @"\a"));
        Assert.Equal(0, _f.Fs.CallCount(FakeFileSystemOperation.DeleteFile));
    }

    [Fact]
    public async Task S18_PlannedOfTheItemCannotBeWritten_AfterTheHeader_FileIsIntact()
    {
        _f.Fs.AddFile(App + @"\a", "1234567");
        var appends = 0;
        _f.Fs.OnOperation = (op, path) =>
        {
            if (op == FakeFileSystemOperation.AppendLine && path.EndsWith("manifest.jsonl", StringComparison.OrdinalIgnoreCase) && ++appends == 2)
            {
                _f.Fs.InjectFault(op, path, IoErrorKind.DiskFull, 1000);
            }
        };

        var result = await Exec(Permanent(Sel(Sized(App + @"\a", 7))));

        Assert.NotEqual(RemovalStatus.DeletedPermanently, Assert.Single(result.Items).Status);
        Assert.True(appends >= 2);
        Assert.True(_f.Fs.Exists(App + @"\a"));
        Assert.Equal(0, _f.Fs.CallCount(FakeFileSystemOperation.DeleteFile));
    }

    // ---- AC-5: partial failure, cancellation, no restore ----

    [Fact]
    public async Task AC5_PartialFailure_SeparatesDeletedFromRemaining_DeletedCannotBeRestored()
    {
        _f.Fs.AddFile(App + @"\a", "123").AddFile(App + @"\b", "4567").AddFile(App + @"\c", "89").MarkBusy(App + @"\b");

        var result = await Exec(Permanent(Sel(Sized(App + @"\a", 3), Sized(App + @"\b", 4), Sized(App + @"\c", 2))));

        Assert.Equal([RemovalStatus.DeletedPermanently, RemovalStatus.Failed, RemovalStatus.DeletedPermanently], result.Items.Select(i => i.Status));
        Assert.Equal("Busy", result.Items[1].ReasonCode);
        Assert.True(_f.Fs.Exists(App + @"\b"));
        Assert.False(_f.Fs.Exists(App + @"\a") || _f.Fs.Exists(App + @"\c"));
        var items = await Items();
        Assert.Equal(QuarantineItemState.DeletedPermanently, items.Single(i => i.Source == App + @"\a").State);
        Assert.Equal(QuarantineItemState.Failed, items.Single(i => i.Source == App + @"\b").State);

        var id = (await _f.World.CreateStore().EnumerateAsync(Ct)).Single().OperationId;
        using var executor = new RestoreExecutor(_f.World.CreateStore(), [new FileRemovalHandler()], _f.World.Journal,
            (targets, _) => Task.FromResult<ForeignInstallIndex?>(new(targets, 1, [], PathTrie.Build([]), [])));
        var restored = await executor.RestoreAsync(new(id), cancellationToken: Ct);
        Assert.DoesNotContain(restored.Items, r => r.Outcome.Status is RestoreStatus.Restored or RestoreStatus.Renamed);
        Assert.False(_f.Fs.Exists(App + @"\a"));
    }

    [Fact]
    public async Task AC5_CancelBetweenElements_NextElementIsNotTouched()
    {
        _f.Fs.AddFile(App + @"\a", "123").AddFile(App + @"\b", "4567").AddFile(App + @"\c", "89");
        using var cancel = new CancellationTokenSource();
        _f.Fs.OnOperation = (op, _) =>
        {
            if (op == FakeFileSystemOperation.DeleteFile)
            {
                cancel.Cancel();
            }
        };

        var result = await Exec(Permanent(Sel(Sized(App + @"\a", 3), Sized(App + @"\b", 4), Sized(App + @"\c", 2))), cancel.Token);

        Assert.True(result.Cancelled);
        Assert.Equal(1, _f.Fs.CallCount(FakeFileSystemOperation.DeleteFile));
        Assert.Equal(2, new[] { "a", "b", "c" }.Count(n => _f.Fs.Exists(App + @"\" + n)));
        Assert.Equal(2, result.Items.Count(i => i.Status == RemovalStatus.NotExecuted));
    }
}
