using NSubstitute;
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

/// <summary>F-050 on the real executors with fakes only (S-17): the order copy → stop → delete, refusals, reconciliation, restore.</summary>
public sealed class ServiceRemovalTests
{
    private const string Name = "DiscordSvc";
    private const string Other = @"C:\Other\other.exe";
    private static readonly string Command = $"\"{Exe}\" --service";

    private readonly RemovalFixture _f = new();
    private readonly FakeServiceManager _svc = new();
    private readonly QuarantineStore _store;

    public ServiceRemovalTests()
    {
        _f.Fs.AddFile(Exe, "exe");
        _f.World.Rules.Add(new ServiceReconcileRule(_svc, _f.World.System.Environment));
        _store = _f.World.CreateStore();
    }

    private ServiceRemovalHandler Handler() =>
        new(_svc, _f.Fs, _f.World.System.Environment, _f.Normalizer, new ListLogger<ServiceRemovalHandler>());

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

    private Finding Svc(string name = Name, string? command = null)
    {
        command ??= Command;
        var evidence = new Evidence(EvidenceKind.ServiceExecutable, Confidence.High, _f.Targets.Primary.Program, $"service:{name}",
            [new(EvidenceDataKeys.Exe, Exe), new(EvidenceDataKeys.Binding, EvidenceDataKeys.BindingCommand), new(EvidenceDataKeys.ServiceCommand, command)]);
        return Finding.Create(new Candidate(new ServiceTarget(name), FindingGroup.Services, [evidence]), _f.Targets.Primary, _f.Targets);
    }

    private Task<RemovalSummary> Run(ForeignInstallIndex? index, params Finding[] items) =>
        Executor().ExecuteAsync(new(_f.Targets, [.. items]), index ?? Index(), cancellationToken: Ct);

    private ServiceDetails Running(string name = Name) => FakeServiceManager.Details(name, Command, ServiceRunState.Running);

    private IReadOnlyList<string> SlotFiles() =>
        [.. WalkFiles(@"C:\$UninstallerQuarantine").Where(p => p.Contains(@"\services\", StringComparison.Ordinal) && p.EndsWith(".json", StringComparison.Ordinal))];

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

    // ---- AC-1 ----

    [Fact]
    public async Task AC1_RunningService_TheCopyIsReadyBeforeTheStop_TheDeleteComesOnlyAfter()
    {
        _svc.Add(Running());
        var copyAtStop = false;
        _svc.OnStop = _ => copyAtStop = SlotFiles().Count == 1;

        var summary = await Run(null, Svc());

        Assert.Equal((RemovalStatus.Quarantined, null), At(summary, 0));
        Assert.True(copyAtStop);
        Assert.Null(_svc.Find(Name));
        var calls = _svc.Calls.Where(c => c.StartsWith("Stop:", StringComparison.Ordinal) || c.StartsWith("Delete:", StringComparison.Ordinal)).ToList();
        Assert.Equal([$"Stop:{Name}", $"Delete:{Name}"], calls);
        var item = await ItemAsync();
        Assert.Equal(QuarantineItemState.InQuarantine, item!.State);
        Assert.Equal(QuarantineItemKind.Service, item.Kind);
        Assert.True(ServiceBackup.Matches(_f.Fs.ReadAllBytes(SlotFiles().Single()), Running()));
        Assert.Contains(_f.World.Journal.Entries, e => e.Data is { } d && d.TryGetValue("detail", out var v) && v == "ServiceStopped");
    }

    [Fact]
    public async Task AC1_StopTimedOut_TheServiceIsNotDeleted_ManifestAndResultSayWhy()
    {
        _svc.Add(Running());
        _svc.StopResult = ServiceStopResult.TimedOut;

        var summary = await Run(null, Svc());

        Assert.Equal((RemovalStatus.Failed, "StopTimeout"), At(summary, 0));
        Assert.NotNull(_svc.Find(Name));
        Assert.DoesNotContain($"Delete:{Name}", _svc.Calls);
        var item = await ItemAsync();
        Assert.Equal(QuarantineItemState.Failed, item!.State);
        Assert.Equal(QuarantineReasons.ServiceStopTimedOut, item.ReasonCode);
    }

    [Fact]
    public async Task AC1_StoppedServiceChangedBeforeTheDelete_IsNotDeleted_TheStopIsReportedApart()
    {
        _svc.Add(Running());
        _svc.OnStop = name => _svc.Mutate(name, d => d with { BinaryPath = $"\"{Other}\"", State = ServiceRunState.Stopped });

        var summary = await Run(null, Svc());

        Assert.Equal(RemovalStatus.Failed, summary.Items[0].Status);
        Assert.DoesNotContain($"Delete:{Name}", _svc.Calls);
        Assert.NotNull(_svc.Find(Name));
        Assert.EndsWith(QuarantineReasons.StoppedSuffix, (await ItemAsync())!.ReasonCode);
    }

    [Fact]
    public async Task AC1_MarkedForDeletion_IsNotCountedAsGone_TheCopyStaysRestorableOnceTheServiceIsReallyGone()
    {
        _svc.Add(Running());
        _svc.DeleteOnlyMarks = true;

        var summary = await Run(null, Svc());

        Assert.Equal((RemovalStatus.Failed, "MarkedForDeletion"), At(summary, 0));
        Assert.Equal(QuarantineItemState.Incomplete, (await ItemAsync())!.State); // no false "removed", no false "failed"
        var later = _f.World.CreateStore();
        await later.ReconcileAsync();
        Assert.Equal(QuarantineItemState.Incomplete, (await ItemAsync(later))!.State); // still marked: checked again at every start
        _svc.Remove(Name); // the last handle closed
        var again = _f.World.CreateStore();
        await again.ReconcileAsync();
        Assert.Equal(QuarantineItemState.InQuarantine, (await ItemAsync(again))!.State);
    }

    // ---- AC-2 ----

    [Theory]
    [InlineData("pathChanged", "ObjectChanged")]
    [InlineData("shared", "ObjectChanged")]
    [InlineData("dependents", "HasDependents")]
    [InlineData("password", "CannotRestoreFully")]
    [InlineData("triggers", "CannotRestoreFully")]
    [InlineData("registryExtras", "CannotRestoreFully")]
    [InlineData("registryUnreadable", "CannotRestoreFully")]
    [InlineData("markedForDeletion", "MarkedForDeletion")]
    public async Task AC2_ChangedAmbiguousOrNotRestorable_IsSkipped_NothingIsWritten(string change, string reason)
    {
        _svc.Add(Running());
        switch (change)
        {
            case "pathChanged":
                _svc.Mutate(Name, d => d with { BinaryPath = $"\"{Exe}\" --service --extra" });
                break;
            case "shared":
                _svc.Mutate(Name, d => d with { ServiceType = 0x20 });
                break;
            case "dependents":
                _svc.Dependents[Name] = ["Child"];
                break;
            case "password":
                _svc.Mutate(Name, d => d with { Account = @".\bob" });
                break;
            case "triggers":
                _svc.Mutate(Name, d => d with { Unrestorable = ["Triggers"] });
                break;
            case "registryExtras": // S-12: a Parameters subkey / Environment value would be lost with the key
                _svc.Mutate(Name, d => d with { Unrestorable = ["RegistrySubKey:Parameters", "RegistryValue:Environment"] });
                break;
            case "registryUnreadable":
                _svc.Mutate(Name, d => d with { Unrestorable = ["Unreadable:Registry"] });
                break;
            default:
                _svc.Mutate(Name, d => d with { MarkedForDeletion = true });
                break;
        }

        var summary = await Run(null, Svc());

        Assert.Equal((RemovalStatus.Skipped, reason), At(summary, 0));
        Assert.Empty(SlotFiles());
        Assert.Null(await ItemAsync());
        Assert.DoesNotContain(_svc.Calls, c => c.StartsWith("Stop:", StringComparison.Ordinal) || c.StartsWith("Delete:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AC2_RegistryExtrasAppearAfterTheCopy_NothingIsDeleted()
    {
        _svc.Add(Running());
        _svc.OnStop = name => _svc.Mutate(name, d => d with { State = ServiceRunState.Stopped, Unrestorable = ["RegistrySubKey:Parameters"] });

        var summary = await Run(null, Svc());

        Assert.Equal(RemovalStatus.Failed, summary.Items[0].Status);
        Assert.DoesNotContain($"Delete:{Name}", _svc.Calls);
        Assert.NotNull(_svc.Find(Name));
    }

    [Fact]
    public async Task AC2_CopyReadsBackDifferently_ServiceIsNeitherStoppedNorDeleted()
    {
        _svc.Add(Running());
        var swapped = false;
        _f.Fs.OnOperation = (op, path) =>
        {
            // The first check of the slot after the write: the content is replaced just before, so the read-back cannot match.
            if (!swapped && op == FakeFileSystemOperation.GetQuarantineSource && path.EndsWith(".json", StringComparison.Ordinal))
            {
                swapped = true;
                _f.Fs.WriteAllBytesAtomic(path, new byte[] { 9, 9, 9 });
            }
        };

        var summary = await Run(null, Svc());

        Assert.True(swapped);
        Assert.Equal((RemovalStatus.Failed, "BackupFailed"), At(summary, 0));
        Assert.Equal(ServiceRunState.Running, _svc.Find(Name)!.State);
        Assert.DoesNotContain(_svc.Calls, c => c.StartsWith("Stop:", StringComparison.Ordinal) || c.StartsWith("Delete:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AC2_ExeInsideAForeignProgramRootNestedInOurs_IsSkipped_NothingIsWritten()
    {
        _svc.Add(Running());
        var nestedRoot = _f.Normalizer.Normalize(Path.GetDirectoryName(Exe)!, PathInputKind.Literal).Value!;
        var nested = new IndexedProgram(new("nested"), "Nested Tool", null, [nestedRoot], [], [], [], NameProfile.Create("Nested Tool", null, []));

        var summary = await Run(Index(nested), Svc());

        Assert.Equal(RemovalStatus.Skipped, summary.Items[0].Status);
        Assert.DoesNotContain(_svc.Calls, c => c.StartsWith("Stop:", StringComparison.Ordinal) || c.StartsWith("Delete:", StringComparison.Ordinal));
        Assert.Empty(SlotFiles());
    }

    [Fact]
    public async Task AC2_ExeNowClaimedByAnotherProgram_IsSkipped_S06()
    {
        _svc.Add(Running());

        var summary = await Run(Index(Rival(Exe)), Svc());

        Assert.Equal((RemovalStatus.Skipped, "S-06"), At(summary, 0));
        Assert.NotNull(_svc.Find(Name));
        Assert.Null(await ItemAsync());
    }

    [Fact]
    public void AC2_CheckRefusesAWindowsFile_S03_AndAnUnknownWindowsFolder()
    {
        var env = _f.World.System.Environment;
        var normalizer = _f.Normalizer;
        var winExe = @"C:\Windows\Tools\tool.exe";
        var command = $"\"{winExe}\"";
        var root = new AnchorRoot(normalizer.Normalize(@"C:\Windows\Tools", PathInputKind.Literal).Value!, AnchorRootSource.InstallLocation);
        var index = new ForeignInstallIndex(_f.Targets, 1, [], PathTrie.Build([]), new() { [_f.Targets.Primary] = [(root, RootTrust.Full)] });
        var checks = new ServiceChecks(index, new OwnershipResolver(index, []));
        var evidence = new Evidence(EvidenceKind.ServiceExecutable, Confidence.High, _f.Targets.Primary.Program, "service:w",
            [new(EvidenceDataKeys.Exe, winExe), new(EvidenceDataKeys.ServiceCommand, command)]);
        var finding = Finding.Create(new Candidate(new ServiceTarget("w"), FindingGroup.Services, [evidence]), _f.Targets.Primary, _f.Targets);

        Assert.Equal("S-03", ServiceLocations.Check(finding, ServiceKind.OwnProcess, command, checks, _f.Fs, env, normalizer, new ListLogger<ServiceRemovalTests>()));

        var unknown = Substitute.For<ISystemEnvironment>();
        unknown.GetKnownFolder(KnownFolder.Windows).Returns((string?)null);
        Assert.Equal("CheckFailed", ServiceLocations.Check(finding, ServiceKind.OwnProcess, command, checks, _f.Fs, unknown, normalizer, new ListLogger<ServiceRemovalTests>()));
    }

    [Fact]
    public async Task AC2_NoReliableCopy_NoFirstChange_EvenWhenTheSlotCannotBeWritten()
    {
        _svc.Add(Running());
        _f.Fs.OnOperation = (op, path) =>
        {
            if (op == FakeFileSystemOperation.AtomicWriteTemp && path.EndsWith(".json", StringComparison.Ordinal))
            {
                _f.Fs.InjectFault(op, path, IoErrorKind.DiskFull);
            }
        };

        var summary = await Run(null, Svc());

        Assert.Equal((RemovalStatus.Failed, "BackupFailed"), At(summary, 0));
        Assert.DoesNotContain(_svc.Calls, c => c.StartsWith("Stop:", StringComparison.Ordinal) || c.StartsWith("Delete:", StringComparison.Ordinal));
        Assert.Equal(ServiceRunState.Running, _svc.Find(Name)!.State);
    }

    // ---- AC-3 ----

    private async Task<QuarantineItem> InterruptedAsync(ServiceDetails original, bool writeCopy = true)
    {
        var session = _store.OpenSession(QuarantineWorld_Info());
        var bytes = ServiceBackup.Encode(original);
        var handle = session.Plan(new(QuarantineItemKind.Service, original.Name, QuarantineSlotKind.Services, bytes.Length)).Item!;
        if (writeCopy)
        {
            _f.Fs.WriteAllBytesAtomic(handle.SlotPath!, bytes);
        }

        var item = (await ItemAsync())!;
        Assert.Equal(QuarantineItemState.Incomplete, item.State);
        return item;
    }

    private static QuarantineSessionInfo QuarantineWorld_Info() => Quarantine.QuarantineWorld.Info();

    [Fact]
    public async Task AC3_ReconcileAfterACrash_GoneWithAValidCopy_IsInQuarantine_AndNothingIsDeleted()
    {
        await InterruptedAsync(Running());

        var later = _f.World.CreateStore();
        await later.ReconcileAsync();

        Assert.Equal(QuarantineItemState.InQuarantine, (await ItemAsync(later))!.State);
        Assert.DoesNotContain(_svc.Calls, c => c.StartsWith("Delete:", StringComparison.Ordinal) || c.StartsWith("Stop:", StringComparison.Ordinal) || c.StartsWith("Create:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AC3_ReconcileAfterACrash_StillThereAndStopped_IsNotRemoved_WithThePartialChange()
    {
        _svc.Add(Running() with { State = ServiceRunState.Stopped });
        await InterruptedAsync(Running());

        var later = _f.World.CreateStore();
        await later.ReconcileAsync();

        var item = (await ItemAsync(later))!;
        Assert.Equal(QuarantineItemState.Failed, item.State);
        Assert.Equal(QuarantineReasons.InterruptedNotMoved + QuarantineReasons.StoppedSuffix, item.ReasonCode);
        Assert.DoesNotContain(_svc.Calls, c => c.StartsWith("Delete:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AC3_ReconcileAfterACrash_GoneWithoutACopy_IsNotFound_NeverOfferedForRestore()
    {
        await InterruptedAsync(Running(), writeCopy: false);

        var later = _f.World.CreateStore();
        await later.ReconcileAsync();

        var item = (await ItemAsync(later))!;
        Assert.Equal(QuarantineItemState.Failed, item.State);
        Assert.Equal(QuarantineReasons.InterruptedNotFound, item.ReasonCode);
    }

    [Fact]
    public async Task AC3_ReconcileWhenTheServiceCannotBeRead_ChangesNothing()
    {
        _svc.Add(Running());
        _svc.Unreadable.Add(Name);
        await InterruptedAsync(Running());

        var later = _f.World.CreateStore();
        await later.ReconcileAsync();

        Assert.Equal(QuarantineItemState.Incomplete, (await ItemAsync(later))!.State);
    }

    [Fact]
    public async Task AC3_CancelBetweenItems_TheNextServiceIsNotTouched()
    {
        _svc.Add(Running("First")).Add(Running("Second"));
        using var cts = new CancellationTokenSource();
        _svc.OnDelete = _ => cts.Cancel();

        var summary = await Executor().ExecuteAsync(new(_f.Targets, [Svc("First"), Svc("Second")]), Index(), cancellationToken: cts.Token);

        Assert.True(summary.Cancelled);
        Assert.Equal(RemovalStatus.Quarantined, summary.Items[0].Status);
        Assert.Equal(RemovalStatus.NotExecuted, summary.Items[1].Status);
        Assert.NotNull(_svc.Find("Second"));
        Assert.DoesNotContain("Stop:Second", _svc.Calls);
    }

    // ---- AC-4 ----

    private async Task<(Guid Operation, QuarantineItem Item)> RemovedAsync()
    {
        _svc.Add(Running());
        Assert.Equal(RemovalStatus.Quarantined, (await Run(null, Svc())).Items[0].Status);
        var record = Assert.Single(await _store.EnumerateAsync(Ct));
        return (record.OperationId, record.Parts.Single().Items.Single());
    }

    private async Task<RestoreSummary> RestoreAsync(Guid operation, ForeignInstallIndex? index = null, bool noIndex = false)
    {
        using var restore = new RestoreExecutor(_store, [Handler()], _f.World.Journal,
            (targets, _) => Task.FromResult<ForeignInstallIndex?>(noIndex ? null : index ?? new(targets, 1, [], PathTrie.Build([]), [])));
        return await restore.RestoreAsync(new(operation), cancellationToken: Ct);
    }

    [Fact]
    public async Task AC4_Restore_CreatesOnly_NeverStarts_ComparesTheParameters_AndMarksTheItem()
    {
        var (operation, _) = await RemovedAsync();

        var restored = await RestoreAsync(operation);

        Assert.Equal(RestoreStatus.Restored, Assert.Single(restored.Items).Outcome.Status);
        var service = _svc.Find(Name)!;
        Assert.Equal(ServiceRunState.Stopped, service.State);
        Assert.Empty(ServiceBackup.Differences(Running(), service));
        Assert.Contains($"Create:{Name}", _svc.Calls);
        Assert.Equal(QuarantineItemState.Restored, (await ItemAsync())!.State);
    }

    [Theory]
    [InlineData("corrupt", RestoreStatus.Corrupt)]
    [InlineData("missing", RestoreStatus.Missing)]
    [InlineData("otherName", RestoreStatus.Corrupt)]
    [InlineData("nameTaken", RestoreStatus.Conflict)]
    [InlineData("foreignPath", RestoreStatus.Rejected)]
    [InlineData("foreignRoot", RestoreStatus.Rejected)]
    [InlineData("exeMissing", RestoreStatus.Rejected)]
    [InlineData("noIndex", RestoreStatus.Rejected)]
    public async Task AC4_CorruptBusyOrForeign_NothingIsWrittenToTheSystem_TheCopyStays(string change, RestoreStatus status)
    {
        var (operation, _) = await RemovedAsync();
        var slot = SlotFiles().Single();
        ForeignInstallIndex? index = null;
        switch (change)
        {
            case "corrupt":
                _f.Fs.WriteAllBytesAtomic(slot, new byte[] { 1, 2, 3, 4 });
                break;
            case "missing":
                _f.Fs.DeleteFile(slot);
                break;
            case "otherName":
                var swapped = ServiceBackup.Encode(Running("Another"));
                _f.Fs.WriteAllBytesAtomic(slot, swapped);
                break;
            case "nameTaken":
                _svc.Add(FakeServiceManager.Details(Name, $"\"{Other}\""));
                break;
            case "foreignPath":
                var rival = Rival(Exe); // a program of the list claims the exe, its root is elsewhere (S-06)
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

        Assert.Equal(status, Assert.Single(restored.Items).Outcome.Status);
        Assert.DoesNotContain($"Create:{Name}", _svc.Calls);
        Assert.Null(change == "nameTaken" ? null : _svc.Find(Name));
        Assert.Equal(QuarantineItemState.InQuarantine, (await ItemAsync())!.State);
    }

    [Fact]
    public async Task AC4_PartialFailureAfterTheCreate_IsReported_TheServiceIsNotDeletedAndNoFalseSuccess()
    {
        var (operation, _) = await RemovedAsync();
        _svc.CreateNotApplied = ["Description"];

        var restored = await RestoreAsync(operation);

        var outcome = Assert.Single(restored.Items).Outcome;
        Assert.Equal(RestoreStatus.Partial, outcome.Status);
        Assert.Equal(["Description"], outcome.Details);
        Assert.NotNull(_svc.Find(Name));
        Assert.DoesNotContain($"Delete:{Name}", _svc.Calls.Skip(_svc.Calls.ToList().IndexOf($"Create:{Name}")));
        Assert.NotEqual(QuarantineItemState.Restored, (await ItemAsync())!.State);
    }

    // ---- contracts ----

    [Theory]
    [InlineData("LocalSystem", false)]
    [InlineData(null, false)]
    [InlineData(@"NT AUTHORITY\LocalService", false)]
    [InlineData(@"NT SERVICE\Foo", false)]
    [InlineData(@"CORP\gmsa$", false)]
    [InlineData(@".\bob", true)]
    [InlineData(@".\bob$", true)]
    [InlineData(@"$", true)]
    [InlineData(@"CORP\bob", true)]
    public void NeedsPassword_OnlyForAccountsWithASecret(string? account, bool needs) =>
        Assert.Equal(needs, ServiceTypes.NeedsPassword(account));

    [Fact]
    public void Backup_RoundTrips_HasNoSecret_AndFindsTheDifferences()
    {
        var details = Running() with
        {
            Dependencies = ["Tcpip", "+Group"],
            RequiredPrivileges = ["SeChangeNotifyPrivilege"],
            Failure = new(86400, "msg", null, [new(1, 60000), new(0, 0)], true),
        };
        var bytes = ServiceBackup.Encode(details);

        Assert.True(ServiceBackup.Matches(bytes, details));
        Assert.Null(ServiceBackup.Decode(bytes.AsSpan(0, bytes.Length - 5)));
        Assert.DoesNotContain("assword", System.Text.Encoding.UTF8.GetString(bytes));
        Assert.Equal([nameof(ServiceDetails.Description)], ServiceBackup.Differences(details, details with { Description = "x" }));
        Assert.Empty(ServiceBackup.Differences(details, details with { State = ServiceRunState.Stopped }));
    }

    [Fact]
    public void ServiceCommandWithAUserProfileVariable_IsNoProof_PS32O2()
    {
        Assert.Null(ServiceLocations.ExeOf(@"""%LOCALAPPDATA%\App\app.exe""", _f.Normalizer));
        Assert.Null(ServiceLocations.ExeOf(@"""%TEMP%\app.exe""", _f.Normalizer));
        Assert.NotNull(ServiceLocations.ExeOf(@"""C:\App\app.exe"" --x", _f.Normalizer));
    }
}
