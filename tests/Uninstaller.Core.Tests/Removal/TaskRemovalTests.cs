using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Scanning;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Removal.RemovalFixture;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>F-051 on the real executors with fakes only (S-17): the order copy → delete, refusals, reconciliation, restore.</summary>
public sealed class TaskRemovalTests
{
    private const string Path = @"\Zorbix\Update";
    private const string Other = @"C:\Other\other.exe";
    private static readonly string Updater = App + @"\updater.exe";

    private readonly RemovalFixture _f = new();
    private readonly FakeTaskScheduler _tasks = new();
    private readonly QuarantineStore _store;

    public TaskRemovalTests()
    {
        _f.Fs.AddFile(Exe, "exe");
        _f.Fs.AddFile(Updater, "exe");
        _f.World.Rules.Add(new TaskReconcileRule(_tasks, _f.World.System.Environment));
        _store = _f.World.CreateStore();
    }

    private TaskRemovalHandler Handler() =>
        new(_tasks, _f.Fs, _f.World.System.Environment, _f.Normalizer, new ListLogger<TaskRemovalHandler>());

    private RemovalExecutor Executor() =>
        new(_f.Fs, _f.Registry, _f.World.System.Environment, _f.Normalizer, _f.Guard, _store, _f.World.Journal, [Handler()], new ListLogger<RemovalExecutor>());

    private ForeignInstallIndex Index(params IndexedProgram[] foreign)
    {
        var root = new AnchorRoot(_f.Normalizer.Normalize(App, PathInputKind.Literal).Value!, AnchorRootSource.InstallLocation);
        return new(_f.Targets, 1, [.. foreign], PathTrie.Build(foreign), new() { [_f.Targets.Primary] = [(root, RootTrust.Full)] });
    }

    private IndexedProgram Rival(string path, string root = @"C:\Other") =>
        new(new("rival"), "Rival Tool", null, [_f.Normalizer.Normalize(root, PathInputKind.Literal).Value!],
            [_f.Normalizer.Normalize(path, PathInputKind.Literal).Value!], [], [], NameProfile.Create("Rival Tool", null, []));

    private static ScheduledTaskDefinition Definition(string path = Path, bool enabled = true) =>
        new(path, enabled, false, [FakeTaskScheduler.Exec($"\"{Exe}\"", "--check"), FakeTaskScheduler.Exec(Updater)]);

    /// <summary>The finding of the search: one proof per action (what F-033 writes).</summary>
    private Finding TaskFinding(ScheduledTaskDefinition? definition = null)
    {
        definition ??= Definition();
        var evidence = definition.Actions.Select((a, i) =>
        {
            var own = a.Path!.Contains(Exe, StringComparison.Ordinal);
            List<KeyValuePair<string, string>> data = own
                ? [new(EvidenceDataKeys.Exe, Exe)]
                : [new(EvidenceDataKeys.Root, App), new(EvidenceDataKeys.ReferencedPaths, Updater)];
            data.Add(new(EvidenceDataKeys.Binding, EvidenceDataKeys.BindingCommand));
            data.Add(new(EvidenceDataKeys.TaskCommand, a.Path!));
            data.Add(new(EvidenceDataKeys.TaskArguments, a.Arguments ?? string.Empty));
            data.Add(new(EvidenceDataKeys.TaskIndex, i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            return new Evidence(EvidenceKind.TaskAction, Confidence.High, _f.Targets.Primary.Program, $"task:{definition.Path}#{i}", data);
        }).ToList();
        return Finding.Create(new Candidate(new ScheduledTaskTarget(definition.Path), FindingGroup.Tasks, evidence), _f.Targets.Primary, _f.Targets);
    }

    private Task<RemovalSummary> Run(ForeignInstallIndex? index, params Finding[] items) =>
        Executor().ExecuteAsync(new(_f.Targets, [.. items]), index ?? Index(), cancellationToken: Ct);

    private IReadOnlyList<string> SlotFiles() =>
        [.. WalkFiles(@"C:\$UninstallerQuarantine").Where(p => p.Contains(@"\tasks\", StringComparison.Ordinal) && p.EndsWith(".xml", StringComparison.Ordinal))];

    private IEnumerable<string> WalkFiles(string folder)
    {
        if (_f.Fs.GetQuarantineSource(folder) is null)
        {
            yield break;
        }

        foreach (var entry in _f.Fs.ListQuarantineSource(folder))
        {
            if (entry.IsDirectory)
            {
                foreach (var inner in WalkFiles(entry.Path))
                {
                    yield return inner;
                }
            }
            else
            {
                yield return entry.Path;
            }
        }
    }

    private async Task<QuarantineItem?> ItemAsync(QuarantineStore? store = null) =>
        (await (store ?? _store).EnumerateAsync(Ct)).SelectMany(r => r.Parts).SelectMany(p => p.Items).SingleOrDefault();

    private static (RemovalStatus, string?) At(RemovalSummary summary, int i) => (summary.Items[i].Status, summary.Items[i].ReasonCode);

    private bool Deleted() => _tasks.Calls.Any(c => c.StartsWith("Delete:", StringComparison.Ordinal));

    /// <summary>F-055 AC-3: in the permanent mode a task is still copied into quarantine before it is deleted (only files lose the restore).</summary>
    [Fact]
    public async Task F055_PermanentMode_TaskDefinitionIsStillSaved_FileIsDeleted()
    {
        var definition = Definition();
        _tasks.Add(definition);
        var original = _tasks.Find(Path)!;
        _f.Fs.AddFile(App + @"\big.bin", "1234567");
        var selected = System.Collections.Immutable.ImmutableArray.Create(_f.File(App + @"\big.bin").WithSize(7), TaskFinding(definition));
        var consent = PermanentDeleteGate.TryConsent(selected, PermanentDeleteGate.Assess(selected, 5), true, PermanentDeleteGate.CaptureIdentities(selected, _f.Fs))!;
        var executor = new RemovalExecutor(_f.Fs, _f.Registry, _f.World.System.Environment, _f.Normalizer, _f.Guard, _store, _f.World.Journal,
            [new FileRemovalHandler(), Handler()], new ListLogger<RemovalExecutor>());

        var summary = await executor.ExecuteAsync(
            new(_f.Targets, selected, QuarantineMode.PermanentByUserChoice) { Consent = consent }, Index(), cancellationToken: Ct);

        Assert.Equal([RemovalStatus.DeletedPermanently, RemovalStatus.Quarantined], summary.Items.Select(i => i.Status));
        Assert.False(_f.Fs.Exists(App + @"\big.bin"));
        Assert.Null(_tasks.Find(Path));
        Assert.True(TaskBackup.Matches(_f.Fs.ReadAllBytes(SlotFiles().Single()), original));
        Assert.Contains((await _store.EnumerateAsync(Ct)).SelectMany(r => r.Parts).SelectMany(p => p.Items),
            i => i.Kind == QuarantineItemKind.ScheduledTask && i.State == QuarantineItemState.InQuarantine);
    }
    [Fact]
    public async Task P77_QuarantineOff_TheTaskCopyIsErasedToo()
    {
        var definition = Definition();
        _tasks.Add(definition);
        var selected = System.Collections.Immutable.ImmutableArray.Create(TaskFinding(definition));
        var consent = PermanentDeleteGate.TryConsent(selected, PermanentDeleteGate.Assess(selected, 5, quarantineDisabled: true), true)!;
        var executor = new RemovalExecutor(_f.Fs, _f.Registry, _f.World.System.Environment, _f.Normalizer, _f.Guard, _store, _f.World.Journal,
            [new FileRemovalHandler(), Handler()], new ListLogger<RemovalExecutor>());

        var summary = await executor.ExecuteAsync(
            new(_f.Targets, selected, QuarantineMode.PermanentByUserChoice) { Consent = consent }, Index(), cancellationToken: Ct);

        Assert.Equal(RemovalStatus.DeletedPermanently, Assert.Single(summary.Items).Status);
        Assert.Null(_tasks.Find(Path));
        Assert.Empty(SlotFiles());
        Assert.Contains(_f.World.Journal.Entries, e => e.Kind == Core.Journal.JournalActionKind.PurgedFromQuarantine);
    }

    // ---- AC-1 ----

    [Fact]
    public async Task AC1_SameNameInTwoFolders_OnlyTheChosenIsRemoved_TheCopyIsReadyBeforeTheDelete_RestoreKeepsEverything()
    {
        var chosen = Definition(@"\A\Update", enabled: false);
        _tasks.Add(chosen).Add(Definition(@"\B\Update"));
        var original = _tasks.Find(@"\A\Update")!;
        var copyAtDelete = false;
        _tasks.OnDelete = _ => copyAtDelete = SlotFiles().Count == 1;

        var summary = await Run(null, TaskFinding(chosen));

        Assert.Equal((RemovalStatus.Quarantined, null), At(summary, 0));
        Assert.True(copyAtDelete);
        Assert.Null(_tasks.Find(@"\A\Update"));
        Assert.NotNull(_tasks.Find(@"\B\Update"));
        Assert.Equal([@"Delete:\A\Update"], _tasks.Calls.Where(c => c.StartsWith("Delete:", StringComparison.Ordinal)));
        var item = await ItemAsync();
        Assert.Equal(QuarantineItemState.InQuarantine, item!.State);
        Assert.Equal(QuarantineItemKind.ScheduledTask, item.Kind);
        Assert.True(TaskBackup.Matches(_f.Fs.ReadAllBytes(SlotFiles().Single()), original));

        var record = Assert.Single(await _store.EnumerateAsync(Ct));
        var restored = await RestoreAsync(record.OperationId);

        Assert.Equal(RestoreStatus.Restored, Assert.Single(restored.Items).Outcome.Status);
        var back = _tasks.Find(@"\A\Update")!;
        Assert.Equal(original.Xml, back.Xml); // actions, triggers, principal and the disabled state
        Assert.False(back.Definition.Enabled);
        Assert.Equal(original.SecurityDescriptor, back.SecurityDescriptor);
        Assert.Equal(QuarantineItemState.Restored, (await ItemAsync())!.State);
    }

    // ---- AC-2 ----

    [Theory]
    [InlineData("secondAction", "ObjectChanged")]
    [InlineData("running", "TaskRunning")]
    [InlineData("account", "CannotRestoreFully")]
    [InlineData("password", "CannotRestoreFully")]
    [InlineData("tokenOrPassword", "CannotRestoreFully")]
    [InlineData("registrationTrigger", "CannotRestoreFully")]
    [InlineData("startWhenAvailable", "CannotRestoreFully")]
    [InlineData("rights", "CannotRestoreFully")]
    [InlineData("comHandler", "CannotRestoreFully")]
    [InlineData("xmlSaysOtherAction", "ObjectChanged")]
    [InlineData("windowsFolder", "S-03")]
    public async Task AC2_ChangedAmbiguousOrNotRestorable_IsSkipped_NothingIsWritten(string change, string reason)
    {
        var definition = Definition(change == "windowsFolder" ? @"\Microsoft\Windows\Zorbix\Update" : Path);
        _tasks.Add(definition);
        switch (change)
        {
            case "secondAction":
                _tasks.MutateDefinition(Path, d => d with { Actions = [.. d.Actions, FakeTaskScheduler.Exec(Other)] });
                break;
            case "running":
                _tasks.Mutate(Path, d => d with { Active = true });
                break;
            case "account":
                _tasks.Mutate(Path, d => d with { AccountResolved = false });
                break;
            case "password":
                _tasks.Mutate(Path, d => d with { Xml = FakeTaskScheduler.XmlOf(d.Definition, logonType: "Password") });
                break;
            case "tokenOrPassword":
                _tasks.Mutate(Path, d => d with { Xml = FakeTaskScheduler.XmlOf(d.Definition, logonType: "InteractiveTokenOrPassword") });
                break;
            case "registrationTrigger":
                _tasks.Mutate(Path, d => d with { Xml = FakeTaskScheduler.XmlOf(d.Definition, triggers: "<RegistrationTrigger/>") });
                break;
            case "startWhenAvailable":
                _tasks.Mutate(Path, d => d with { Xml = FakeTaskScheduler.XmlOf(d.Definition, triggers: "<CalendarTrigger/>", startWhenAvailable: true) });
                break;
            case "rights":
                _tasks.Mutate(Path, d => d with { SecurityDescriptor = null, Unrestorable = ["Unreadable:SecurityDescriptor"] });
                break;
            case "comHandler":
                _tasks.MutateDefinition(Path, d => d with { Actions = [.. d.Actions, new(TaskActionKind.ComHandler)] });
                break;
            case "xmlSaysOtherAction":
                _tasks.Mutate(Path, d => d with { Xml = FakeTaskScheduler.XmlOf(d.Definition with { Actions = [FakeTaskScheduler.Exec(Other)] }) });
                break;
            default:
                break;
        }

        var summary = await Run(null, TaskFinding(definition));

        Assert.Equal((RemovalStatus.Skipped, reason), At(summary, 0));
        Assert.Empty(SlotFiles());
        Assert.Null(await ItemAsync());
        Assert.False(Deleted());
        Assert.NotNull(_tasks.Find(definition.Path));
    }

    /// <summary>S-09: another program installed the same file, so what starts it is needed too.</summary>
    [Fact]
    public async Task S09_TheExeIsShared_NothingIsRemoved()
    {
        _tasks.Add(Definition());
        _f.Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\SharedDLLs", Exe, RegistryValue.DWord(2));

        var summary = await Run(null, TaskFinding());

        Assert.Equal((RemovalStatus.Skipped, "S-09"), At(summary, 0));
        Assert.False(Deleted());
        Assert.Null(await ItemAsync());
    }

    [Fact]
    public async Task AC2_ExeNowClaimedByAnotherProgram_IsSkipped_S06_NotDeleted()
    {
        _tasks.Add(Definition());

        var summary = await Run(Index(Rival(Exe)), TaskFinding());

        Assert.Equal((RemovalStatus.Skipped, "S-06"), At(summary, 0));
        Assert.False(Deleted());
        Assert.Null(await ItemAsync());
    }

    [Fact]
    public async Task AC2_ExeInsideAForeignProgramRootNestedInOurs_IsSkipped_NothingIsWritten()
    {
        _tasks.Add(Definition());
        var nestedRoot = _f.Normalizer.Normalize(App, PathInputKind.Literal).Value!;
        var nested = new IndexedProgram(new("nested"), "Nested Tool", null, [nestedRoot], [], [], [], NameProfile.Create("Nested Tool", null, []));

        var summary = await Run(Index(nested), TaskFinding());

        Assert.Equal(RemovalStatus.Skipped, summary.Items[0].Status);
        Assert.False(Deleted());
        Assert.Empty(SlotFiles());
    }

    [Fact]
    public async Task AC2_UnreadableTask_IsNotTouched()
    {
        _tasks.Add(Definition());
        _tasks.Unreadable.Add(Path);

        var summary = await Run(null, TaskFinding());

        Assert.Equal(RemovalStatus.Failed, summary.Items[0].Status); // access denied: reported as it is, nothing written
        Assert.False(Deleted());
        Assert.Null(await ItemAsync());
    }

    [Fact]
    public async Task AC2_ChangedBetweenTheCopyAndTheDelete_IsNotDeleted_O1()
    {
        _tasks.Add(Definition());
        _tasks.OnDetails = (path, number) =>
        {
            if (number == 2) // the read right before the delete: a second action of someone else appeared
            {
                _tasks.OnDetails = null;
                _tasks.MutateDefinition(path, d => d with { Actions = [.. d.Actions, FakeTaskScheduler.Exec(Other)] });
            }
        };

        var summary = await Run(null, TaskFinding());

        Assert.Equal((RemovalStatus.Failed, "ObjectChanged"), At(summary, 0));
        Assert.False(Deleted());
        Assert.NotNull(_tasks.Find(Path));
        Assert.Equal(QuarantineItemState.Failed, (await ItemAsync())!.State);
    }

    [Fact]
    public async Task R12_GoneBetweenTheCopyAndTheDelete_OneOutcome_QuarantinedInManifestAndResult_NoDelete()
    {
        _tasks.Add(Definition());
        _tasks.OnDetails = (path, number) =>
        {
            if (number == 2)
            {
                _tasks.Remove(path);
            }
        };

        var summary = await Run(null, TaskFinding());

        Assert.Equal((RemovalStatus.Quarantined, null), At(summary, 0));
        Assert.Equal(QuarantineItemState.InQuarantine, (await ItemAsync())!.State);
        Assert.False(Deleted());
    }

    [Fact]
    public async Task AC2_StartsAfterTheCopy_ARunningTaskIsNotDeleted()
    {
        _tasks.Add(Definition());
        _tasks.OnDetails = (path, number) =>
        {
            if (number == 2)
            {
                _tasks.Mutate(path, d => d with { Active = true });
            }
        };

        var summary = await Run(null, TaskFinding());

        Assert.Equal((RemovalStatus.Failed, "TaskRunning"), At(summary, 0));
        Assert.False(Deleted());
    }

    [Fact]
    public async Task AC2_NoReliableCopy_NoFirstChange_EvenWhenTheSlotCannotBeWritten()
    {
        _tasks.Add(Definition());
        _f.Fs.OnOperation = (op, path) =>
        {
            if (op == FakeFileSystemOperation.AtomicWriteTemp && path.EndsWith(".xml", StringComparison.Ordinal))
            {
                _f.Fs.InjectFault(op, path, IoErrorKind.DiskFull);
            }
        };

        var summary = await Run(null, TaskFinding());

        Assert.Equal((RemovalStatus.Failed, "BackupFailed"), At(summary, 0));
        Assert.False(Deleted());
        Assert.NotNull(_tasks.Find(Path));
    }

    [Fact]
    public async Task AC2_CopyReadsBackDifferently_TheTaskIsNotDeleted()
    {
        _tasks.Add(Definition());
        var swapped = false;
        _f.Fs.OnOperation = (op, path) =>
        {
            if (!swapped && op == FakeFileSystemOperation.GetQuarantineSource && path.EndsWith(".xml", StringComparison.Ordinal))
            {
                swapped = true;
                _f.Fs.WriteAllBytesAtomic(path, new byte[] { 9, 9, 9 });
            }
        };

        var summary = await Run(null, TaskFinding());

        Assert.True(swapped);
        Assert.Equal((RemovalStatus.Failed, "BackupFailed"), At(summary, 0));
        Assert.False(Deleted());
    }

    [Fact]
    public async Task AC2_TheTaskCannotBeReadBeforeTheDelete_IsNotDeleted()
    {
        _tasks.Add(Definition());
        _tasks.OnDetails = (path, number) =>
        {
            if (number == 2)
            {
                _tasks.Unreadable.Add(path);
            }
        };

        var summary = await Run(null, TaskFinding());

        Assert.Equal((RemovalStatus.Failed, "CheckFailed"), At(summary, 0));
        Assert.False(Deleted());
        Assert.Equal(QuarantineItemState.Failed, (await ItemAsync())!.State);
    }

    [Theory]
    [InlineData(IoErrorKind.AccessDenied, "AccessDenied")]
    [InlineData(IoErrorKind.Other, "DeleteFailed")]
    public async Task AC2_TheDeleteIsRefused_ResultAndRecordSayWhy(IoErrorKind error, string reason)
    {
        _tasks.Add(Definition());
        _tasks.DeleteFailure = error;

        var summary = await Run(null, TaskFinding());

        Assert.Equal((RemovalStatus.Failed, reason), At(summary, 0));
        var item = await ItemAsync();
        Assert.Equal((QuarantineItemState.Failed, $"TaskDeleteFailed.{error}"), (item!.State, item.ReasonCode));
    }

    /// <summary>"Cannot tell" after the deletion is neither a success nor a failure: the next start reads the system and decides (FR-4).</summary>
    [Fact]
    public async Task AC3_TheResultCannotBeRead_IsDecidedAtTheNextStart()
    {
        _tasks.Add(Definition());
        _tasks.OnDelete = path => _tasks.Unreadable.Add(path);

        var summary = await Run(null, TaskFinding());

        Assert.Equal((RemovalStatus.Failed, "CheckFailed"), At(summary, 0));
        Assert.Equal(QuarantineItemState.Incomplete, (await ItemAsync())!.State);
        _tasks.Unreadable.Clear();
        var later = _f.World.CreateStore();
        await later.ReconcileAsync();
        Assert.Equal(QuarantineItemState.InQuarantine, (await ItemAsync(later))!.State);
    }

    [Fact]
    public async Task AC2_TheDeleteFails_NothingIsReportedAsRemoved()
    {
        _tasks.Add(Definition());
        _tasks.DeleteDoesNothing = true;

        var summary = await Run(null, TaskFinding());

        Assert.Equal((RemovalStatus.Failed, "DeleteFailed"), At(summary, 0));
        Assert.Equal(QuarantineItemState.Failed, (await ItemAsync())!.State);
        Assert.NotNull(_tasks.Find(Path));
    }

    [Fact]
    public async Task OnlyTheTaskGoes_TheFolderAndTheOtherTasksStay_NothingIsRunOrChanged()
    {
        _tasks.Add(Definition()).Add(Definition(@"\Zorbix\Other"));

        await Run(null, TaskFinding());

        Assert.NotNull(_tasks.Find(@"\Zorbix\Other"));
        Assert.All(_tasks.Calls, c => Assert.True(c.StartsWith("Details:", StringComparison.Ordinal) || c.StartsWith("Delete:", StringComparison.Ordinal), c));
    }

    // ---- AC-3 ----

    private async Task InterruptedAsync(ScheduledTaskDetails original, bool writeCopy = true)
    {
        var session = _store.OpenSession(Quarantine.QuarantineWorld.Info());
        var bytes = TaskBackup.Encode(original);
        var handle = session.Plan(new(QuarantineItemKind.ScheduledTask, original.Definition.Path, QuarantineSlotKind.Tasks, bytes.Length)).Item!;
        if (writeCopy)
        {
            _f.Fs.WriteAllBytesAtomic(handle.SlotPath!, bytes);
        }

        Assert.Equal(QuarantineItemState.Incomplete, (await ItemAsync())!.State);
    }

    [Fact]
    public async Task AC3_ReconcileAfterACrash_GoneWithAValidCopy_IsInQuarantine_AndNothingIsDeleted()
    {
        await InterruptedAsync(FakeTaskScheduler.Details(Definition()));

        var later = _f.World.CreateStore();
        await later.ReconcileAsync();

        Assert.Equal(QuarantineItemState.InQuarantine, (await ItemAsync(later))!.State);
        Assert.False(Deleted());
        Assert.DoesNotContain(_tasks.Calls, c => c.StartsWith("Register:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AC3_ReconcileAfterACrash_StillThere_IsNotRemoved_NoSecondDelete()
    {
        _tasks.Add(Definition());
        await InterruptedAsync(_tasks.Find(Path)!);

        var later = _f.World.CreateStore();
        await later.ReconcileAsync();

        var item = (await ItemAsync(later))!;
        Assert.Equal(QuarantineItemState.Failed, item.State);
        Assert.Equal(QuarantineReasons.InterruptedNotMoved, item.ReasonCode);
        Assert.False(Deleted());
    }

    [Fact]
    public async Task AC3_ReconcileAfterACrash_GoneWithoutACopy_IsNotFound_NeverOfferedForRestore()
    {
        await InterruptedAsync(FakeTaskScheduler.Details(Definition()), writeCopy: false);

        var later = _f.World.CreateStore();
        await later.ReconcileAsync();

        var item = (await ItemAsync(later))!;
        Assert.Equal(QuarantineItemState.Failed, item.State);
        Assert.Equal(QuarantineReasons.InterruptedNotFound, item.ReasonCode);
    }

    [Fact]
    public async Task AC3_ReconcileWhenTheTaskCannotBeRead_ChangesNothing()
    {
        _tasks.Add(Definition());
        _tasks.Unreadable.Add(Path);
        await InterruptedAsync(_tasks.Find(Path)!);

        var later = _f.World.CreateStore();
        await later.ReconcileAsync();

        Assert.Equal(QuarantineItemState.Incomplete, (await ItemAsync(later))!.State);
    }

    [Fact]
    public async Task AC3_CancelBetweenItems_TheNextTaskIsNotTouched()
    {
        var first = Definition(@"\Zorbix\First");
        var second = Definition(@"\Zorbix\Second");
        _tasks.Add(first).Add(second);
        using var cts = new CancellationTokenSource();
        _tasks.OnDelete = _ => cts.Cancel();

        var summary = await Executor().ExecuteAsync(new(_f.Targets, [TaskFinding(first), TaskFinding(second)]), Index(), cancellationToken: cts.Token);

        Assert.True(summary.Cancelled);
        Assert.Equal(RemovalStatus.Quarantined, summary.Items[0].Status);
        Assert.Equal(RemovalStatus.NotExecuted, summary.Items[1].Status);
        Assert.NotNull(_tasks.Find(@"\Zorbix\Second"));
        Assert.DoesNotContain(@"Delete:\Zorbix\Second", _tasks.Calls);
    }

    [Fact]
    public async Task AC3_TaskAlreadyGone_IsAbsent_NothingIsWritten()
    {
        var summary = await Run(null, TaskFinding());

        Assert.Equal(RemovalStatus.AlreadyAbsent, summary.Items[0].Status);
        Assert.Empty(SlotFiles());
        Assert.False(Deleted());
    }

    // ---- AC-4 ----

    private async Task<Guid> RemovedAsync()
    {
        _tasks.Add(Definition());
        Assert.Equal(RemovalStatus.Quarantined, (await Run(null, TaskFinding())).Items[0].Status);
        return Assert.Single(await _store.EnumerateAsync(Ct)).OperationId;
    }

    private async Task<RestoreSummary> RestoreAsync(Guid operation, ForeignInstallIndex? index = null, bool noIndex = false)
    {
        using var restore = new RestoreExecutor(_store, [Handler()], _f.World.Journal,
            (targets, _) => Task.FromResult<ForeignInstallIndex?>(noIndex ? null : index ?? new(targets, 1, [], PathTrie.Build([]), [])));
        return await restore.RestoreAsync(new(operation), cancellationToken: Ct);
    }

    [Theory]
    [InlineData("otherName", RestoreStatus.Corrupt, "InvalidMetadata")]
    [InlineData("password", RestoreStatus.Rejected, "CannotRestoreFully")]
    [InlineData("nameTaken", RestoreStatus.Conflict, "NameTaken")]
    [InlineData("foreignPath", RestoreStatus.Rejected, "ForeignPath")]
    [InlineData("foreignRoot", RestoreStatus.Rejected, "ForeignPath")]
    [InlineData("exeMissing", RestoreStatus.Rejected, "ExecutableMissing")]
    [InlineData("windowsExe", RestoreStatus.Rejected, "WindowsPath")]
    [InlineData("relativeCommand", RestoreStatus.Rejected, "InvalidCommand")]
    [InlineData("noIndex", RestoreStatus.Rejected, "ProgramListUnavailable")]
    public async Task AC4_CorruptBusyOrForeign_NothingIsWrittenToTheSystem_TheCopyStays(string change, RestoreStatus status, string reason)
    {
        var operation = await RemovedAsync();
        var slot = SlotFiles().Single();
        ForeignInstallIndex? index = null;
        switch (change)
        {
            case "otherName":
                SlotCopies.Substitute(_f.Fs, slot, Copy(Definition(@"\Zorbix\U")));
                break;
            case "password":
                SlotCopies.Substitute(_f.Fs, slot, TaskBackup.Encode(new TaskCopy(Path, FakeTaskScheduler.XmlOf(Short(Exe), triggers: string.Empty, logonType: "Password"), FakeTaskScheduler.Sddl)));
                break;
            case "windowsExe":
                SlotCopies.Substitute(_f.Fs, slot, Copy(Short(@"C:\Windows\x.exe")));
                break;
            case "relativeCommand":
                SlotCopies.Substitute(_f.Fs, slot, Copy(Short("x.exe")));
                break;
            case "nameTaken":
                _tasks.Add(new ScheduledTaskDefinition(Path, true, false, [FakeTaskScheduler.Exec(Other)]));
                break;
            case "foreignPath":
                var rival = Rival(Exe);
                index = new(_f.Targets, 1, [rival], PathTrie.Build([rival]), []);
                break;
            case "foreignRoot":
                var owner = Rival(Exe, App);
                index = new(_f.Targets, 1, [owner], PathTrie.Build([owner]), []);
                break;
            case "exeMissing":
                _f.Fs.DeleteFile(Exe);
                break;
            default:
                break;
        }

        var restored = await RestoreAsync(operation, index, noIndex: change == "noIndex");

        var outcome = Assert.Single(restored.Items).Outcome;
        Assert.Equal((status, reason), (outcome.Status, outcome.Reason));
        Assert.DoesNotContain($"Register:{Path}", _tasks.Calls);
        Assert.Equal(change == "nameTaken", _tasks.Find(Path) is not null);
        Assert.Equal(QuarantineItemState.InQuarantine, (await ItemAsync())!.State);
    }

    private static byte[] Copy(ScheduledTaskDefinition task) => TaskBackup.Encode(FakeTaskScheduler.Details(task));

    private static ScheduledTaskDefinition Short(string exe) => new(Path, true, false, [FakeTaskScheduler.Exec(exe)]);

    [Theory]
    [MemberData(nameof(SlotCopies.Spoiled), MemberType = typeof(SlotCopies))]
    public async Task AC4_SpoiledCopy_NothingIsWrittenToTheSystem(string how, RestoreStatus status, string reason)
    {
        var operation = await RemovedAsync();
        SlotCopies.Spoil(_f.Fs, SlotFiles().Single(), how);

        var outcome = Assert.Single((await RestoreAsync(operation)).Items).Outcome;

        Assert.Equal((status, reason), (outcome.Status, outcome.Reason));
        Assert.DoesNotContain($"Register:{Path}", _tasks.Calls);
        Assert.Equal(QuarantineItemState.InQuarantine, (await ItemAsync())!.State);
        Assert.Null(_tasks.Find(Path));
    }

    [Fact]
    public async Task AC4_RecordTheRemovalNeverWrites_IsNeitherRestoredNorReconciled()
    {
        await RemovedAsync();

        await SlotCopies.AssertOnlyOursAreUsedAsync((await ItemAsync())!, _store, Handler(), new TaskReconcileRule(_tasks, _f.World.System.Environment), _f);

        Assert.DoesNotContain($"Register:{Path}", _tasks.Calls);
    }

    [Fact]
    public async Task AC4_OriginalFolderMissing_NothingIsCreated_TheCopyStays()
    {
        var operation = await RemovedAsync();
        _tasks.MissingFolders.Add(@"\Zorbix");

        var restored = await RestoreAsync(operation);

        var outcome = Assert.Single(restored.Items).Outcome;
        Assert.Equal((RestoreStatus.Failed, "FolderMissing"), (outcome.Status, outcome.Reason));
        Assert.Null(_tasks.Find(Path));
        Assert.Equal(QuarantineItemState.InQuarantine, (await ItemAsync())!.State);
    }

    [Fact]
    public async Task AC4_PartialFailureAfterTheCreate_IsReported_TheTaskIsNotDeletedAndNoFalseSuccess()
    {
        var operation = await RemovedAsync();
        _tasks.AfterRegister = d => d with { Xml = d.Xml.Replace("<Enabled>true</Enabled><Hidden>", "<Enabled>false</Enabled><Hidden>", StringComparison.Ordinal) };
        var deletesBefore = _tasks.Calls.Count(c => c.StartsWith("Delete:", StringComparison.Ordinal));

        var restored = await RestoreAsync(operation);

        var outcome = Assert.Single(restored.Items).Outcome;
        Assert.Equal((RestoreStatus.Partial, "SettingsDiffer"), (outcome.Status, outcome.Reason));
        Assert.Equal(["Definition"], outcome.Details);
        Assert.NotNull(_tasks.Find(Path));
        Assert.Equal(deletesBefore, _tasks.Calls.Count(c => c.StartsWith("Delete:", StringComparison.Ordinal)));
        Assert.NotEqual(QuarantineItemState.Restored, (await ItemAsync())!.State);
    }

    [Fact]
    public async Task AC4_NeverStartsTheTask_OnlyReadsAndCreates()
    {
        var operation = await RemovedAsync();

        await RestoreAsync(operation);

        Assert.Equal([$"Register:{Path}"], _tasks.Calls.Where(c => c.StartsWith("Register:", StringComparison.Ordinal)));
        Assert.All(_tasks.Calls, c => Assert.Matches("^(Details|Delete|Register):", c));
    }

    [Fact]
    public async Task AC2_FolderOfTheExeBecomesALinkAfterTheScan_IsSkipped_S13_NothingIsWritten()
    {
        _tasks.Add(Definition());
        _f.Fs.AddDirectory(@"C:\Elsewhere");
        _f.Fs.ReplaceWithJunction(App, @"C:\Elsewhere");

        var summary = await Run(null, TaskFinding());

        Assert.Equal(RemovalStatus.Skipped, summary.Items[0].Status);
        Assert.Equal("S-13", summary.Items[0].ReasonCode);
        Assert.False(Deleted());
        Assert.Empty(SlotFiles());
    }

    [Fact]
    public async Task AC2_WindowsFolderUnknown_IsSkipped_CheckFailed_NothingIsWritten()
    {
        _tasks.Add(Definition());
        _f.World.System.Environment.SetKnownFolder(KnownFolder.Windows, null);

        var summary = await Run(null, TaskFinding());

        Assert.Equal(RemovalStatus.Skipped, summary.Items[0].Status);
        Assert.False(Deleted());
        Assert.Empty(SlotFiles());
    }

    [Fact]
    public async Task AC4_ExeIsALinkNow_RestoreIsRejected_NothingIsCreated()
    {
        var operation = await RemovedAsync();
        _f.Fs.AddDirectory(@"C:\Elsewhere");
        _f.Fs.ReplaceWithJunction(App, @"C:\Elsewhere");

        var restored = await RestoreAsync(operation);

        Assert.Equal(RestoreStatus.Rejected, Assert.Single(restored.Items).Outcome.Status);
        Assert.DoesNotContain($"Register:{Path}", _tasks.Calls);
        Assert.Null(_tasks.Find(Path));
    }

    // ---- contracts ----

    [Theory]
    [InlineData(@"\Microsoft\Windows\Defrag\Task", true)]
    [InlineData(@"\microsoft\windows\x", true)]
    [InlineData(@"\Microsoft\Office\Update", false)]
    [InlineData(@"\Zorbix\Update", false)]
    [InlineData(@"Zorbix\Update", true)]
    [InlineData(@"\Zorbix\..\Update", true)]
    [InlineData(@"\Zorbix\", true)]
    public void WindowsAndMalformedPaths_AreNeverOurs(string path, bool refused) =>
        Assert.Equal(refused, TaskLocations.IsWindowsTaskPath(path));

    [Fact]
    public void Backup_RoundTripsVerbatim_HasNoSecret_RejectsADtd_AndFindsTheDifferences()
    {
        var details = FakeTaskScheduler.Details(Definition()) with { Xml = FakeTaskScheduler.XmlOf(Definition()) + "\r\n<!-- a\r\nb -->" };
        var bytes = TaskBackup.Encode(details);

        Assert.True(TaskBackup.Matches(bytes, details));
        Assert.Equal(details.Xml, TaskBackup.Decode(bytes)!.Xml);
        Assert.Null(TaskBackup.Decode(bytes.AsSpan(0, bytes.Length - 5)));
        Assert.DoesNotContain("assword", System.Text.Encoding.UTF8.GetString(bytes));
        Assert.Null(TaskBackup.Decode(System.Text.Encoding.UTF8.GetBytes("<!DOCTYPE x [<!ENTITY e SYSTEM \"file:///c:/x\">]><UninstallerTaskBackup schema=\"1\"><Path>\\a</Path><Task>&e;</Task></UninstallerTaskBackup>")));
        var copy = TaskBackup.Decode(bytes)!;
        Assert.Empty(TaskBackup.Differences(copy, details));
        Assert.Equal(["SecurityDescriptor"], TaskBackup.Differences(copy, details with { SecurityDescriptor = "O:SY" }));
        Assert.Equal(["Definition"], TaskBackup.Differences(copy, details with { Definition = Definition(enabled: false), Xml = FakeTaskScheduler.XmlOf(Definition(enabled: false)) }));
    }

    [Fact]
    public void RestoreRefusal_RegistrationTriggerPasswordAndNonExec_CannotBeRecreated()
    {
        var plain = Definition();
        Assert.Null(TaskQuarantine.RestoreRefusal(FakeTaskScheduler.XmlOf(plain), false));
        Assert.Equal("CannotRestoreFully", TaskQuarantine.RestoreRefusal(FakeTaskScheduler.XmlOf(plain), true));
        Assert.Equal("CannotRestoreFully", TaskQuarantine.RestoreRefusal(FakeTaskScheduler.XmlOf(plain, triggers: "<TimeTrigger/><RegistrationTrigger/>"), false));
        Assert.Equal("CannotRestoreFully", TaskQuarantine.RestoreRefusal(FakeTaskScheduler.XmlOf(plain, logonType: "Password"), false));
        Assert.Equal("CannotRestoreFully", TaskQuarantine.RestoreRefusal("not xml", false));
        Assert.Equal("CannotRestoreFully", TaskQuarantine.RestoreRefusal(FakeTaskScheduler.XmlOf(plain, triggers: "<TimeTrigger/>", startWhenAvailable: true), false));
        Assert.Equal("CannotRestoreFully", TaskQuarantine.RestoreRefusal(FakeTaskScheduler.XmlOf(plain, triggers: "<CalendarTrigger/>", startWhenAvailable: true), false));
        Assert.Null(TaskQuarantine.RestoreRefusal(FakeTaskScheduler.XmlOf(plain, triggers: "<TimeTrigger/>"), false)); // no catch-up: a past start is not run
        Assert.Null(TaskQuarantine.RestoreRefusal(FakeTaskScheduler.XmlOf(plain, startWhenAvailable: true), false)); // only a logon trigger
    }

    [Fact]
    public void Check_RefusesAWindowsTask_S03_EvenWithAnOwnExe()
    {
        var definition = Definition(@"\Microsoft\Windows\Zorbix\Update");
        var index = Index();
        var checks = new ServiceChecks(index, new OwnershipResolver(index, []), _ => false);

        Assert.Equal("S-03", TaskLocations.Check(TaskFinding(definition), definition, checks, _f.Fs, _f.World.System.Environment, _f.Normalizer, new ListLogger<TaskRemovalTests>()));
    }
}
