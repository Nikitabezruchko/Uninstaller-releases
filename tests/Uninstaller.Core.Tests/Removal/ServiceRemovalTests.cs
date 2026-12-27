using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Journal;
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
    private TimeSpan _goneTimeout = TimeSpan.Zero;

    public ServiceRemovalTests()
    {
        _f.Fs.AddFile(Exe, "exe");
        _f.World.Rules.Add(new ServiceReconcileRule(_svc, _f.World.System.Environment));
        _store = _f.World.CreateStore();
    }

    private ServiceRemovalHandler Handler() =>
        new(_svc, _f.Fs, _f.World.System.Environment, _f.Normalizer, new ListLogger<ServiceRemovalHandler>()) { GoneTimeout = _goneTimeout };

    private RemovalExecutor Executor(IJournal? journal = null) =>
        new(_f.Fs, _f.Registry, _f.World.System.Environment, _f.Normalizer, _f.Guard, _store, journal ?? _f.World.Journal, [Handler()], new ListLogger<RemovalExecutor>());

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

    /// <summary>P-87: Windows took the deletion, but the service is still readable like any other. "Not removed" would be final, and the copy lost.</summary>
    [Fact]
    public async Task AC1_DeletedButStillSeen_IsNotRecordedAsNotRemoved_TheCopyIsRestorableOnceItIsGone()
    {
        _svc.Add(Running());
        _svc.DeleteDoesNothing = true;

        var summary = await Run(null, Svc());

        Assert.Equal((RemovalStatus.Failed, "MarkedForDeletion"), At(summary, 0));
        Assert.Equal(QuarantineItemState.Incomplete, (await ItemAsync())!.State);
        _svc.Remove(Name);
        var later = _f.World.CreateStore();
        await later.ReconcileAsync();
        Assert.Equal(QuarantineItemState.InQuarantine, (await ItemAsync(later))!.State);
    }

    [Fact]
    public async Task AC1_GoneAMomentAfterTheDeletion_IsInQuarantineAtOnce()
    {
        _goneTimeout = TimeSpan.FromSeconds(30);
        _svc.Add(Running());
        _svc.DeleteOnlyMarks = true;
        var reads = 0;
        _svc.OnRead = name =>
        {
            if (_svc.Find(name) is { MarkedForDeletion: true } && ++reads == 3)
            {
                _svc.Remove(name); // Windows takes the record away in the background
            }
        };

        var summary = await Run(null, Svc());

        Assert.Equal(RemovalStatus.Quarantined, summary.Items[0].Status);
        Assert.Equal(QuarantineItemState.InQuarantine, (await ItemAsync())!.State);
    }

    /// <summary>P-87: without the registry key nobody can say whether the service is marked for deletion, so the record waits.</summary>
    [Fact]
    public async Task AC3_WhetherItIsMarkedCannotBeRead_TheRecordStaysOpen()
    {
        _svc.Add(Running());
        _svc.DeleteOnlyMarks = true;
        await Run(null, Svc());
        _svc.Mutate(Name, d => d with { MarkedForDeletion = false, Unrestorable = [ServiceDetails.UnreadableKey] });

        var later = _f.World.CreateStore();
        await later.ReconcileAsync();

        Assert.Equal(QuarantineItemState.Incomplete, (await ItemAsync(later))!.State);
    }

    /// <summary>FR-3: the plan names the main service first; the one that depends on it goes before it.</summary>
    [Fact]
    public async Task AC2_ServicesOfOneProgramDependOnEachOther_AllGo()
    {
        AddChain();

        var summary = await Run(null, Svc("Main"), Svc("Middle"), Svc("Last"));

        Assert.All(summary.Items, i => Assert.Equal(RemovalStatus.Quarantined, i.Status));
        Assert.Equal(["Main", "Middle", "Last"], summary.Items.Select(i => ((ServiceTarget)i.Finding.Target).ServiceName));
        Assert.Equal(["Delete:Last", "Delete:Middle", "Delete:Main"], _svc.Calls.Where(c => c.StartsWith("Delete:", StringComparison.Ordinal)));
        Assert.Equal(3, _f.World.Journal.Entries.Count(e => e.Kind == JournalActionKind.RemovalItemResult)); // one result each, however many tries
    }

    /// <summary>F-049: a refusal that did not get into the journal stops the removal, and the next service stays.</summary>
    [Fact]
    public async Task F049_TheRefusalIsNotJournaled_NoOtherServiceIsTouched()
    {
        AddChain();
        var journal = Substitute.For<IJournal>();
        journal.WriteAsync(Arg.Any<JournalEntry>(), Arg.Any<CancellationToken>()).Returns(c =>
            c.Arg<JournalEntry>().Kind == JournalActionKind.RemovalActionResult ? new JournalWriteResult(IoErrorKind.DiskFull) : JournalWriteResult.Success);

        var summary = await Executor(journal).ExecuteAsync(new(_f.Targets, [Svc("Main"), Svc("Last")]), Index(), cancellationToken: Ct);

        Assert.Equal("JournalUnavailable", summary.FailureCode);
        Assert.Equal((RemovalStatus.NotExecuted, "JournalUnavailable"), At(summary, 1));
        Assert.DoesNotContain(_svc.Calls, c => c.StartsWith("Stop:", StringComparison.Ordinal) || c.StartsWith("Delete:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CancelledBetweenTheTries_TheServicesThatWaitAreNotExecuted()
    {
        AddChain();
        using var cancel = new CancellationTokenSource();
        var release = _svc.OnDelete!;
        _svc.OnDelete = name =>
        {
            release(name);
            cancel.Cancel();
        };

        var summary = await Executor().ExecuteAsync(new(_f.Targets, [Svc("Main"), Svc("Middle"), Svc("Last")]), Index(), cancellationToken: cancel.Token);

        Assert.True(summary.Cancelled);
        Assert.Equal([RemovalStatus.NotExecuted, RemovalStatus.NotExecuted, RemovalStatus.Quarantined], summary.Items.Select(i => i.Status));
        Assert.NotNull(_svc.Find("Main"));
    }

    /// <summary>S-12: another program deletes the service while we stop it — it will disappear, so "not removed" would lose the copy.</summary>
    [Fact]
    public async Task DeletedBySomebodyElseMeanwhile_TheCopyIsRestorableOnceItIsGone()
    {
        _svc.Add(Running());
        _svc.OnStop = name => _svc.Mutate(name, d => d with { State = ServiceRunState.Stopped, MarkedForDeletion = true });

        var summary = await Run(null, Svc());

        Assert.Equal((RemovalStatus.Failed, "MarkedForDeletion"), At(summary, 0));
        Assert.DoesNotContain($"Delete:{Name}", _svc.Calls);
        Assert.Equal(QuarantineItemState.Incomplete, (await ItemAsync())!.State);
        _svc.Remove(Name);
        var later = _f.World.CreateStore();
        await later.ReconcileAsync();
        Assert.Equal(QuarantineItemState.InQuarantine, (await ItemAsync(later))!.State);
    }

    /// <summary>FR-3: a service that nobody chose, stopped or not, keeps the ones it needs.</summary>
    [Fact]
    public async Task AC2_ADependentServiceStays_SoDoTheOnesItNeeds()
    {
        AddChain();

        var summary = await Run(null, Svc("Main"), Svc("Middle"));

        Assert.All(summary.Items, i => Assert.Equal((RemovalStatus.Skipped, "HasDependents"), (i.Status, i.ReasonCode)));
        Assert.DoesNotContain(_svc.Calls, c => c.StartsWith("Stop:", StringComparison.Ordinal) || c.StartsWith("Delete:", StringComparison.Ordinal));
        Assert.Null(await ItemAsync());
    }

    /// <summary>Last needs Middle, Middle needs Main.</summary>
    private void AddChain()
    {
        _svc.Add(Running("Main")).Add(Running("Middle")).Add(Running("Last"));
        _svc.Dependents["Main"] = ["Middle"];
        _svc.Dependents["Middle"] = ["Last"];
        _svc.OnDelete = name =>
        {
            foreach (var (of, by) in _svc.Dependents.ToList())
            {
                _svc.Dependents[of] = [.. by.Where(d => d != name)];
            }
        };
    }

    /// <summary>F-055, P-77: with the file quarantine off the copy is erased only when the service is really gone.</summary>
    [Theory]
    [InlineData(false, RemovalStatus.DeletedPermanently, 0)]
    [InlineData(true, RemovalStatus.Failed, 1)]
    public async Task QuarantineOff_TheCopyIsErasedOnlyWithTheService(bool held, RemovalStatus status, int copies)
    {
        _svc.Add(Running());
        _svc.DeleteOnlyMarks = held;
        var service = Svc();

        var summary = await Executor().ExecuteAsync(new(_f.Targets, [service], QuarantineMode.PermanentByUserChoice)
        {
            Consent = PermanentDeleteGate.TryConsent([service], PermanentDeleteGate.Assess([service], 1, quarantineDisabled: true), true,
                PermanentDeleteGate.CaptureIdentities([service], _f.Fs, withFolders: true)),
        }, Index(), cancellationToken: Ct);

        Assert.Equal(status, summary.Items[0].Status);
        Assert.Equal(copies, SlotFiles().Count);
    }

    /// <summary>S-09: another program installed the same file, so its service is needed too.</summary>
    [Fact]
    public async Task S09_TheExeIsShared_TheServiceStays()
    {
        _svc.Add(Running());
        _f.Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\SharedDLLs", Exe, RegistryValue.DWord(2));

        var summary = await Run(null, Svc());

        Assert.Equal((RemovalStatus.Skipped, "S-09"), At(summary, 0));
        Assert.Empty(SlotFiles());
        Assert.NotNull(_svc.Find(Name));
    }

    /// <summary>P-87: the same where another rule refuses the file first — S-12 for the exe, S-03 for a file in the arguments.</summary>
    [Theory]
    [InlineData(Exe, "exFAT")]
    [InlineData(@"C:\Windows\System32\bar.dll", "NTFS")]
    public async Task S09_TheSharedFileIsRefusedForAnotherReasonFirst_TheServiceStays(string shared, string fileSystem)
    {
        var command = $"{Command} \"{shared}\"";
        _svc.Add(FakeServiceManager.Details(Name, command, ServiceRunState.Running));
        _f.World.System.Environment.AddVolume(@"C:\", VolumeKind.Fixed, fileSystem, isSystem: true);
        _f.Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\SharedDLLs", shared, RegistryValue.DWord(2));

        var summary = await Run(null, Svc(command: command));

        Assert.Equal((RemovalStatus.Skipped, "S-09"), At(summary, 0));
        Assert.NotNull(_svc.Find(Name));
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
        var checks = new ServiceChecks(index, new OwnershipResolver(index, []), _ => false);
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

    /// <summary>The system refuses or fails at one step: the service stays, the result and the record say why (S-12, S-18).</summary>
    [Theory]
    [InlineData("stopRefused", "StopRefused", "ServiceStopRefused")]
    [InlineData("stopDenied", "AccessDenied", "ServiceStopFailed.AccessDenied")]
    [InlineData("stopFails", "StopFailed", "ServiceStopFailed.Other")]
    [InlineData("dependentAppears", "HasDependents", "HasDependents.Stopped")]
    [InlineData("unreadableAfterTheStop", "CheckFailed", "CheckFailed.Stopped")]
    [InlineData("deleteDenied", "AccessDenied", "ServiceDeleteFailed.AccessDenied.Stopped")]
    [InlineData("deleteFails", "DeleteFailed", "ServiceDeleteFailed.Other.Stopped")]
    public async Task AC2_TheSystemFailsAtOneStep_TheServiceStays_ResultAndRecordSayWhy(string step, string reason, string record)
    {
        _svc.Add(Running());
        switch (step)
        {
            case "stopRefused":
                _svc.StopResult = ServiceStopResult.Refused;
                break;
            case "stopDenied":
                _svc.StopFails = IoErrorKind.AccessDenied;
                break;
            case "stopFails":
                _svc.StopFails = IoErrorKind.Other;
                break;
            case "dependentAppears":
                _svc.OnStop = name => _svc.Dependents[name] = ["Child"];
                break;
            case "unreadableAfterTheStop":
                _svc.OnStop = name => _svc.DetailsUnreadable.Add(name);
                break;
            case "deleteDenied":
                _svc.DeleteFails = IoErrorKind.AccessDenied;
                break;
            default:
                _svc.DeleteFails = IoErrorKind.Other;
                break;
        }

        var summary = await Run(null, Svc());

        Assert.Equal((RemovalStatus.Failed, reason), At(summary, 0));
        Assert.NotNull(_svc.Find(Name));
        var item = await ItemAsync();
        Assert.Equal((QuarantineItemState.Failed, record), (item!.State, item.ReasonCode));
    }

    [Theory]
    [InlineData(IoErrorKind.AccessDenied, RemovalStatus.Failed, "AccessDenied")]
    [InlineData(IoErrorKind.Other, RemovalStatus.Skipped, "CheckFailed")]
    public async Task AC2_ServiceCannotBeRead_NothingIsWritten(IoErrorKind error, RemovalStatus status, string reason)
    {
        _svc.Add(Running());
        _svc.DetailsUnreadable.Add(Name);
        _svc.DetailsError = error;

        var summary = await Run(null, Svc());

        Assert.Equal((status, reason), At(summary, 0));
        Assert.Null(await ItemAsync());
        Assert.DoesNotContain(_svc.Calls, c => c.StartsWith("Stop:", StringComparison.Ordinal) || c.StartsWith("Delete:", StringComparison.Ordinal));
    }

    /// <summary>S-12: no record, no change. A quarantine that cannot be written to at all ends the whole run.</summary>
    [Theory]
    [InlineData(false, "QuarantineUnavailable", RemovalStatus.Failed)]
    [InlineData(true, "ManifestWriteFailed", RemovalStatus.NotExecuted)]
    public async Task AC2_NoRecordCanBeWritten_NothingIsStoppedOrDeleted(bool diskFull, string reason, RemovalStatus next)
    {
        _svc.Add(Running("First")).Add(Running("Second"));
        if (diskFull)
        {
            _f.Fs.OnOperation = (op, path) =>
            {
                if (op == FakeFileSystemOperation.AppendLine)
                {
                    _f.Fs.InjectFault(op, path, IoErrorKind.DiskFull);
                }
            };
        }
        else
        {
            _f.Fs.AddFile(@"C:\$UninstallerQuarantine", "a file where the folder should be");
        }

        var summary = await Run(null, Svc("First"), Svc("Second"));

        Assert.Equal((RemovalStatus.Failed, reason), At(summary, 0));
        Assert.Equal(next, summary.Items[1].Status);
        Assert.DoesNotContain(_svc.Calls, c => c.StartsWith("Stop:", StringComparison.Ordinal) || c.StartsWith("Delete:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AC2_AnArgumentInTheFolderOfAnotherSelectedProgram_IsSkipped_S05()
    {
        var command = Command + " \"C:\\Game\\save.db\"";
        _svc.Add(Running() with { BinaryPath = command });
        var game = _f.Targets.Additional[0];
        var other = new IndexedProgram(game.Program, "Game", game, [_f.Normalizer.Normalize(@"C:\Game", PathInputKind.Literal).Value!], [], [], [],
            NameProfile.Create("Game", null, []));

        var summary = await Run(Index(other), Svc(command: command));

        Assert.Equal((RemovalStatus.Skipped, "S-05"), At(summary, 0));
        Assert.NotNull(_svc.Find(Name));
        Assert.Null(await ItemAsync());
    }

    [Fact]
    public async Task AC2_FolderOfTheExeBecomesALinkAfterTheScan_IsSkipped_S13_NothingIsWritten()
    {
        _svc.Add(Running());
        _f.Fs.AddDirectory(@"C:\Elsewhere");
        _f.Fs.ReplaceWithJunction(App, @"C:\Elsewhere");

        var summary = await Run(null, Svc());

        Assert.Equal((RemovalStatus.Skipped, "S-13"), At(summary, 0));
        Assert.NotNull(_svc.Find(Name));
        Assert.Null(await ItemAsync());
    }

    // ---- AC-3 ----

    /// <summary>Gone before the run, or removed by someone else while it was being stopped: nothing is deleted; the copy made meanwhile is kept.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AC3_ServiceIsGoneAlready_IsAbsent_NothingIsDeleted(bool meanwhile)
    {
        if (meanwhile)
        {
            _svc.Add(Running());
            _svc.StopResult = ServiceStopResult.AlreadyStopped;
            _svc.OnStop = name => _svc.Remove(name);
        }

        var summary = await Run(null, Svc());

        Assert.Equal((RemovalStatus.AlreadyAbsent, null), At(summary, 0));
        Assert.Equal(meanwhile ? QuarantineItemState.InQuarantine : null, (await ItemAsync())?.State);
        Assert.DoesNotContain($"Delete:{Name}", _svc.Calls);
    }

    /// <summary>"Cannot tell" after the deletion is neither a success nor a failure: the next start reads the system and decides (FR-4).</summary>
    [Fact]
    public async Task AC3_TheResultCannotBeRead_IsDecidedAtTheNextStart()
    {
        _svc.Add(Running());
        _svc.ReadFailsAfterDelete = true;

        var summary = await Run(null, Svc());

        Assert.Equal((RemovalStatus.Failed, "CheckFailed"), At(summary, 0));
        Assert.Equal(QuarantineItemState.Incomplete, (await ItemAsync())!.State);
        _svc.ReadFailsAfterDelete = false;
        var later = _f.World.CreateStore();
        await later.ReconcileAsync();
        Assert.Equal(QuarantineItemState.InQuarantine, (await ItemAsync(later))!.State);
    }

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
        var (operation, _) = await RemovedAsync();
        var slot = SlotFiles().Single();
        ForeignInstallIndex? index = null;
        switch (change)
        {
            case "otherName":
                SlotCopies.Substitute(_f.Fs, slot, ServiceBackup.Encode(Running("Another")));
                break;
            case "password":
                SlotCopies.Substitute(_f.Fs, slot, ServiceBackup.Encode(Running() with { Account = @".\bob", Description = null }));
                break;
            case "windowsExe":
                SlotCopies.Substitute(_f.Fs, slot, ServiceBackup.Encode(Running() with { BinaryPath = @"C:\Windows\x.exe" }));
                break;
            case "relativeCommand":
                SlotCopies.Substitute(_f.Fs, slot, ServiceBackup.Encode(Running() with { BinaryPath = "x.exe" }));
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

        var outcome = Assert.Single(restored.Items).Outcome;
        Assert.Equal((status, reason), (outcome.Status, outcome.Reason));
        Assert.DoesNotContain($"Create:{Name}", _svc.Calls);
        Assert.Null(change == "nameTaken" ? null : _svc.Find(Name));
        Assert.Equal(QuarantineItemState.InQuarantine, (await ItemAsync())!.State);
    }

    [Theory]
    [MemberData(nameof(SlotCopies.Spoiled), MemberType = typeof(SlotCopies))]
    public async Task AC4_SpoiledCopy_NothingIsWrittenToTheSystem(string how, RestoreStatus status, string reason)
    {
        var (operation, _) = await RemovedAsync();
        SlotCopies.Spoil(_f.Fs, SlotFiles().Single(), how);

        var outcome = Assert.Single((await RestoreAsync(operation)).Items).Outcome;

        Assert.Equal((status, reason), (outcome.Status, outcome.Reason));
        Assert.DoesNotContain($"Create:{Name}", _svc.Calls);
        Assert.Equal(QuarantineItemState.InQuarantine, (await ItemAsync())!.State);
        Assert.Null(_svc.Find(Name));
    }

    [Fact]
    public async Task AC4_RecordTheRemovalNeverWrites_IsNeitherRestoredNorReconciled()
    {
        var (_, item) = await RemovedAsync();

        await SlotCopies.AssertOnlyOursAreUsedAsync(item, _store, Handler(), new ServiceReconcileRule(_svc, _f.World.System.Environment), _f);

        Assert.DoesNotContain($"Create:{Name}", _svc.Calls);
    }

    [Theory]
    [InlineData(IoErrorKind.AlreadyExists, RestoreStatus.Conflict, "NameTaken")]
    [InlineData(IoErrorKind.AccessDenied, RestoreStatus.Failed, "AccessDenied")]
    public async Task AC4_TheCreateFails_IsNotReportedAsRestored(IoErrorKind failure, RestoreStatus status, string reason)
    {
        var (operation, _) = await RemovedAsync();
        _svc.CreateFails = failure;

        var outcome = Assert.Single((await RestoreAsync(operation)).Items).Outcome;

        Assert.Equal((status, reason), (outcome.Status, outcome.Reason));
        Assert.Equal(QuarantineItemState.InQuarantine, (await ItemAsync())!.State);
    }

    [Fact]
    public async Task AC4_PartialFailureAfterTheCreate_IsReported_TheServiceIsNotDeletedAndNoFalseSuccess()
    {
        var (operation, _) = await RemovedAsync();
        _svc.CreateNotApplied = ["Description"];

        var restored = await RestoreAsync(operation);

        var outcome = Assert.Single(restored.Items).Outcome;
        Assert.Equal((RestoreStatus.Partial, "SettingsNotApplied"), (outcome.Status, outcome.Reason));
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
