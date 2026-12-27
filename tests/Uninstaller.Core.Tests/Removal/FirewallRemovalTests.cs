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

/// <summary>F-052 on the real executors with fakes only (S-17): the order copy → remove, refusals, reconciliation, restore.</summary>
public sealed class FirewallRemovalTests
{
    private const string RuleName = "Zorbix block out";
    private const string Other = @"C:\Other\other.exe";

    private readonly RemovalFixture _f = new();
    private readonly FakeFirewall _fw = new();
    private readonly QuarantineStore _store;

    public FirewallRemovalTests()
    {
        _f.Fs.AddFile(Exe, "exe");
        _f.World.Rules.Add(new FirewallReconcileRule(_fw, _f.World.System.Environment));
        _store = _f.World.CreateStore();
    }

    private FirewallRemovalHandler Handler() =>
        new(_fw, _f.Fs, _f.World.System.Environment, _f.Normalizer, new ListLogger<FirewallRemovalHandler>());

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

    /// <summary>A disabled outbound block rule of the private profile with a restricted remote address (what AC-1 needs to keep).</summary>
    private static FirewallRuleDefinition Definition(string name = RuleName, string application = Exe, int profiles = 2) =>
        new(name, "Zorbix block", application, null, FirewallDirection.Out, false, false, profiles, FirewallRuleSource.Local);

    private FakeFirewall AddRule(string name = RuleName)
    {
        var definition = Definition(name);
        return _fw.Add(definition, FakeFirewall.DataOf(definition) with { RemoteAddresses = "192.168.1.0/24", LocalPorts = "8080,8443", Interfaces = ["Ethernet"], Grouping = "Zorbix" });
    }

    /// <summary>The finding of the search: one proof (what F-037 writes).</summary>
    private Finding RuleFinding(string name = RuleName, FirewallRuleDefinition? at = null)
    {
        at ??= Definition(name);
        List<KeyValuePair<string, string>> data =
        [
            new(EvidenceDataKeys.Exe, Exe),
            new(EvidenceDataKeys.Binding, EvidenceDataKeys.BindingCommand),
            new(EvidenceDataKeys.FirewallApplication, at.ApplicationName!),
            new(EvidenceDataKeys.FirewallDirection, FirewallLocations.DirectionText(at.Direction)),
            new(EvidenceDataKeys.FirewallAction, FirewallLocations.ActionText(at.Allow)),
            new(EvidenceDataKeys.FirewallProfiles, FirewallLocations.ProfilesText(at.Profiles)),
            new(EvidenceDataKeys.FirewallEnabled, FirewallLocations.EnabledText(at.Enabled)),
        ];
        var evidence = new Evidence(EvidenceKind.FirewallApplication, Confidence.High, _f.Targets.Primary.Program, $"firewall:{name}", data);
        return Finding.Create(new Candidate(new FirewallRuleTarget(name), FindingGroup.Firewall, [evidence]), _f.Targets.Primary, _f.Targets);
    }

    private Task<RemovalSummary> Run(ForeignInstallIndex? index, params Finding[] items) =>
        Executor().ExecuteAsync(new(_f.Targets, [.. items]), index ?? Index(), cancellationToken: Ct);

    private IReadOnlyList<string> SlotFiles() =>
        [.. WalkFiles(@"C:\$UninstallerQuarantine").Where(p => p.Contains(@"\firewall\", StringComparison.Ordinal) && p.EndsWith(".json", StringComparison.Ordinal))];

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

    private bool Removed() => _fw.Calls.Any(c => c.StartsWith("Remove:", StringComparison.Ordinal));

    // ---- AC-1 ----

    [Fact]
    public async Task AC1_DisabledRuleWithRestrictedAddresses_OnlyTheChosenGoes_TheCopyIsReadyBeforeTheRemove_RestoreKeepsEverything()
    {
        AddRule();
        _fw.Add("Zorbix neighbour", Exe); // another rule of the same program: not chosen, not touched
        var original = _fw.FindData(RuleName)!;
        var copyAtRemove = false;
        _fw.OnRemove = _ => copyAtRemove = SlotFiles().Count == 1;

        var summary = await Run(null, RuleFinding());

        Assert.Equal((RemovalStatus.Quarantined, null), At(summary, 0));
        Assert.True(copyAtRemove);
        Assert.Equal(0, _fw.Count(RuleName));
        Assert.Equal(1, _fw.Count("Zorbix neighbour"));
        Assert.Equal([$"Remove:{RuleName}"], _fw.Calls.Where(c => c.StartsWith("Remove:", StringComparison.Ordinal)));
        var item = await ItemAsync();
        Assert.Equal(QuarantineItemState.InQuarantine, item!.State);
        Assert.Equal(QuarantineItemKind.FirewallRule, item.Kind);
        Assert.True(FirewallBackup.Matches(_f.Fs.ReadAllBytes(SlotFiles().Single()), original));
        Assert.Contains(_f.World.Journal.Entries, e => e.Target?.Type == JournalTargetType.FirewallRule && e.Target.Path == RuleName); // S-18

        var record = Assert.Single(await _store.EnumerateAsync(Ct));
        var restored = await RestoreAsync(record.OperationId);

        Assert.Equal(RestoreStatus.Restored, Assert.Single(restored.Items).Outcome.Status);
        var back = _fw.FindData(RuleName)!;
        Assert.Equal(original, back with { Interfaces = original.Interfaces }); // every parameter
        Assert.Equal(original.Interfaces, back.Interfaces);
        Assert.False(back.Enabled);
        Assert.Equal("192.168.1.0/24", back.RemoteAddresses);
        Assert.Equal(FirewallDirection.Out, back.Direction);
        Assert.False(back.Allow);
        Assert.Equal(2, back.Profiles);
        Assert.Equal(1, _fw.Count("Zorbix neighbour"));
        Assert.Equal(QuarantineItemState.Restored, (await ItemAsync())!.State);
    }

    // ---- AC-2 ----

    [Theory]
    [InlineData("sameNameOtherCase", "ObjectChanged")]
    [InlineData("sameNameDisabledPolicy", "ObjectChanged")]
    [InlineData("profile", "ObjectChanged")]
    [InlineData("enabled", "ObjectChanged")]
    [InlineData("otherExe", "ObjectChanged")]
    [InlineData("policy", "ObjectChanged")]
    [InlineData("package", "ObjectChanged")]
    [InlineData("unreadableName", "CheckFailed")]
    [InlineData("owner", "CannotRestoreFully")]
    [InlineData("authorizedUsers", "CannotRestoreFully")]
    [InlineData("secureFlags", "CannotRestoreFully")]
    [InlineData("unreadableProperty", "CannotRestoreFully")]
    public async Task AC2_ChangedAmbiguousOrNotRestorable_IsSkipped_NothingIsWritten(string change, string reason)
    {
        AddRule();
        var finding = RuleFinding(); // made from the rule as it was found
        switch (change)
        {
            case "sameNameOtherCase":
                _fw.Add(RuleName.ToUpperInvariant(), Exe, FirewallDirection.In); // the twin of the other protocol / direction
                break;
            case "sameNameDisabledPolicy":
                _fw.Add(RuleName + " ", Exe, FirewallDirection.In, enabled: false, source: FirewallRuleSource.Policy);
                break;
            case "profile":
                _fw.Change(RuleName, d => d with { Profiles = 4 });
                break;
            case "enabled":
                _fw.Change(RuleName, d => d with { Enabled = true });
                break;
            case "otherExe":
                _fw.Change(RuleName, d => d with { ApplicationName = Other });
                break;
            case "policy":
                _fw.Change(RuleName, d => d with { Source = FirewallRuleSource.Policy });
                break;
            case "package":
                _fw.Change(RuleName, d => d with { HasPackage = true });
                break;
            case "unreadableName":
                _fw.AddUnreadable(string.Empty);
                break;
            case "owner":
                _fw.ChangeData(RuleName, d => d with { LocalUserOwner = "S-1-5-21-1-2-3-1001" });
                break;
            case "authorizedUsers":
                _fw.ChangeData(RuleName, d => d with { LocalUserAuthorizedList = "O:LSD:(A;;CC;;;S-1-5-21-1-2-3-1001)" });
                break;
            case "secureFlags":
                _fw.ChangeData(RuleName, d => d with { SecureFlags = 1 });
                break;
            case "unreadableProperty":
                _fw.MarkUnreadableProperties(RuleName, "LocalPorts");
                break;
            default:
                break;
        }

        var summary = await Run(null, finding);

        Assert.Equal((RemovalStatus.Skipped, reason), At(summary, 0));
        Assert.Empty(SlotFiles());
        Assert.Null(await ItemAsync());
        Assert.False(Removed());
        Assert.True(_fw.Count(RuleName) >= 1);
    }

    [Fact]
    public async Task AC2_TheFindingWithoutTheProfileAndStateProof_IsSkipped_MissingSafetyData()
    {
        AddRule();
        var bare = new Evidence(EvidenceKind.FirewallApplication, Confidence.High, _f.Targets.Primary.Program, "firewall:x",
        [
            new(EvidenceDataKeys.Exe, Exe), new(EvidenceDataKeys.Binding, EvidenceDataKeys.BindingCommand), new(EvidenceDataKeys.FirewallApplication, Exe),
            new(EvidenceDataKeys.FirewallDirection, "Out"), new(EvidenceDataKeys.FirewallAction, "Block"),
        ]);
        var finding = Finding.Create(new Candidate(new FirewallRuleTarget(RuleName), FindingGroup.Firewall, [bare]), _f.Targets.Primary, _f.Targets);

        var summary = await Run(null, finding);

        Assert.Equal((RemovalStatus.Skipped, "MissingSafetyData"), At(summary, 0));
        Assert.False(Removed());
        Assert.Empty(SlotFiles());
    }

    /// <summary>F-055, P-77: the file quarantine is off — the copy of a removed rule is erased by the same run.</summary>
    [Fact]
    public async Task QuarantineOff_TheRuleGoes_ItsCopyIsErased()
    {
        AddRule();
        var rule = RuleFinding();

        var summary = await Executor().ExecuteAsync(new(_f.Targets, [rule], QuarantineMode.PermanentByUserChoice)
        {
            Consent = PermanentDeleteGate.TryConsent([rule], PermanentDeleteGate.Assess([rule], 1, quarantineDisabled: true), true,
                PermanentDeleteGate.CaptureIdentities([rule], _f.Fs, withFolders: true)),
        }, Index(), cancellationToken: Ct);

        Assert.Equal(RemovalStatus.DeletedPermanently, summary.Items[0].Status);
        Assert.True(Removed());
        Assert.Empty(SlotFiles());
    }

    /// <summary>S-09: another program installed the same file, so what starts it is needed too.</summary>
    [Fact]
    public async Task S09_TheExeIsShared_NothingIsRemoved()
    {
        AddRule();
        _f.Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\SharedDLLs", Exe, RegistryValue.DWord(2));

        var summary = await Run(null, RuleFinding());

        Assert.Equal((RemovalStatus.Skipped, "S-09"), At(summary, 0));
        Assert.False(Removed());
        Assert.Null(await ItemAsync());
    }

    [Fact]
    public async Task AC2_ExeNowClaimedByAnotherProgram_IsSkipped_S06_NotRemoved()
    {
        AddRule();

        var summary = await Run(Index(Rival(Exe)), RuleFinding());

        Assert.Equal((RemovalStatus.Skipped, "S-06"), At(summary, 0));
        Assert.False(Removed());
        Assert.Null(await ItemAsync());
    }

    [Fact]
    public async Task AC2_ExeInsideAForeignProgramRootNestedInOurs_IsSkipped_NothingIsWritten()
    {
        AddRule();
        var nestedRoot = _f.Normalizer.Normalize(App, PathInputKind.Literal).Value!;
        var nested = new IndexedProgram(new("nested"), "Nested Tool", null, [nestedRoot], [], [], [], NameProfile.Create("Nested Tool", null, []));

        var summary = await Run(Index(nested), RuleFinding());

        Assert.Equal(RemovalStatus.Skipped, summary.Items[0].Status);
        Assert.False(Removed());
        Assert.Empty(SlotFiles());
    }

    [Fact]
    public async Task AC2_FolderOfTheExeBecomesALinkAfterTheScan_IsSkipped_S13_NothingIsWritten()
    {
        AddRule();
        _f.Fs.AddDirectory(@"C:\Elsewhere");
        _f.Fs.ReplaceWithJunction(App, @"C:\Elsewhere");

        var summary = await Run(null, RuleFinding());

        Assert.Equal((RemovalStatus.Skipped, "S-13"), At(summary, 0));
        Assert.False(Removed());
        Assert.Empty(SlotFiles());
    }

    [Fact]
    public async Task AC2_UnreadableRuleOfAnotherName_DoesNotBlock_ButTheUnreadableRuleItselfIsNeverTouched()
    {
        AddRule();
        _fw.AddUnreadable("a-locked");

        var summary = await Run(null, RuleFinding());

        Assert.Equal(RemovalStatus.Quarantined, summary.Items[0].Status);
        Assert.Equal(1, _fw.Count("a-locked"));
    }

    [Fact]
    public async Task AC2_ChangedBetweenTheCopyAndTheRemove_IsNotRemoved_O1()
    {
        AddRule();
        _fw.OnDetails = (name, number) =>
        {
            if (number == 2) // the read right before the remove: the profile of the rule changed
            {
                _fw.OnDetails = null;
                _fw.Change(name, d => d with { Profiles = 4 });
            }
        };

        var summary = await Run(null, RuleFinding());

        Assert.Equal((RemovalStatus.Failed, "ObjectChanged"), At(summary, 0));
        Assert.False(Removed());
        Assert.Equal(1, _fw.Count(RuleName));
        Assert.Equal(QuarantineItemState.Failed, (await ItemAsync())!.State);
    }

    [Fact]
    public async Task AC2_ATwinAppearsAfterTheCopy_IsNotRemoved_TheRemoveWouldTakeBoth()
    {
        AddRule();
        _fw.OnDetails = (name, number) =>
        {
            if (number == 2)
            {
                _fw.OnDetails = null;
                _fw.Add(name, Exe, FirewallDirection.In); // the fake removes every rule of the name: the code must never ask
            }
        };

        var summary = await Run(null, RuleFinding());

        Assert.Equal((RemovalStatus.Failed, "ObjectChanged"), At(summary, 0));
        Assert.False(Removed());
        Assert.Equal(2, _fw.Count(RuleName));
    }

    [Fact]
    public async Task R12_GoneBetweenTheCopyAndTheRemove_OneOutcome_QuarantinedInManifestAndResult_NoRemove()
    {
        AddRule();
        _fw.OnDetails = (name, number) =>
        {
            if (number == 2)
            {
                _fw.Remove(name);
            }
        };

        var summary = await Run(null, RuleFinding());

        Assert.Equal((RemovalStatus.Quarantined, null), At(summary, 0));
        Assert.Equal(QuarantineItemState.InQuarantine, (await ItemAsync())!.State);
        Assert.False(Removed());
    }

    [Fact]
    public async Task AC2_NoReliableCopy_NoFirstChange_EvenWhenTheSlotCannotBeWritten()
    {
        AddRule();
        _f.Fs.OnOperation = (op, path) =>
        {
            if (op == FakeFileSystemOperation.AtomicWriteTemp && path.EndsWith(".json", StringComparison.Ordinal))
            {
                _f.Fs.InjectFault(op, path, IoErrorKind.DiskFull);
            }
        };

        var summary = await Run(null, RuleFinding());

        Assert.Equal((RemovalStatus.Failed, "BackupFailed"), At(summary, 0));
        Assert.False(Removed());
        Assert.Equal(1, _fw.Count(RuleName));
    }

    [Fact]
    public async Task AC2_CopyReadsBackDifferently_TheRuleIsNotRemoved()
    {
        AddRule();
        var swapped = false;
        _f.Fs.OnOperation = (op, path) =>
        {
            if (!swapped && op == FakeFileSystemOperation.GetQuarantineSource && path.EndsWith(".json", StringComparison.Ordinal))
            {
                swapped = true;
                _f.Fs.WriteAllBytesAtomic(path, new byte[] { 9, 9, 9 });
            }
        };

        var summary = await Run(null, RuleFinding());

        Assert.True(swapped);
        Assert.Equal((RemovalStatus.Failed, "BackupFailed"), At(summary, 0));
        Assert.False(Removed());
    }

    [Fact]
    public async Task AC2_TheRemoveDoesNothing_NothingIsReportedAsRemoved()
    {
        AddRule();
        _fw.RemoveDoesNothing = true;

        var summary = await Run(null, RuleFinding());

        Assert.Equal((RemovalStatus.Failed, "DeleteFailed"), At(summary, 0));
        Assert.Equal(QuarantineItemState.Failed, (await ItemAsync())!.State);
        Assert.Equal(1, _fw.Count(RuleName));
    }

    [Fact]
    public async Task AC2_TheRemoveIsDenied_IsReportedAsDenied_TheCopyOutcomeIsFailed()
    {
        AddRule();
        _fw.RemoveFailure = IoErrorKind.AccessDenied;

        var summary = await Run(null, RuleFinding());

        Assert.Equal((RemovalStatus.Failed, "AccessDenied"), At(summary, 0));
        Assert.Equal(QuarantineItemState.Failed, (await ItemAsync())!.State);
    }

    [Fact]
    public async Task AC2_TheRulesCannotBeReadBeforeTheRemove_IsNotRemoved()
    {
        AddRule();
        _fw.OnDetails = (_, number) => _fw.ListFailure = number == 2 ? new SystemIoException(IoErrorKind.Other, "firewall") : null;

        var summary = await Run(null, RuleFinding());

        Assert.Equal((RemovalStatus.Failed, "CheckFailed"), At(summary, 0));
        Assert.False(Removed());
        _fw.ListFailure = null;
        Assert.Equal(QuarantineItemState.Failed, (await ItemAsync())!.State);
    }

    /// <summary>"Cannot tell" after the remove (no pass, or an entry without a name that could be ours) is decided at the next start (FR-4).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AC3_TheResultCannotBeRead_IsDecidedAtTheNextStart(bool unnamed)
    {
        AddRule();
        _fw.OnRemove = _ =>
        {
            if (unnamed)
            {
                _fw.AddUnreadable(string.Empty);
            }
            else
            {
                _fw.ListFailure = new SystemIoException(IoErrorKind.Other, "firewall");
            }
        };

        var summary = await Run(null, RuleFinding());

        Assert.Equal((RemovalStatus.Failed, "CheckFailed"), At(summary, 0));
        Assert.Equal(QuarantineItemState.Incomplete, (await ItemAsync())!.State);
        _fw.ListFailure = null;
        _fw.Remove(string.Empty);
        var later = _f.World.CreateStore();
        await later.ReconcileAsync();
        Assert.Equal(QuarantineItemState.InQuarantine, (await ItemAsync(later))!.State);
    }

    [Fact]
    public void AC2_CheckRefusesARuleOfAWindowsFile_S03()
    {
        const string exe = @"C:\Windows\Tools\tool.exe";
        var root = new AnchorRoot(_f.Normalizer.Normalize(@"C:\Windows\Tools", PathInputKind.Literal).Value!, AnchorRootSource.InstallLocation);
        var index = new ForeignInstallIndex(_f.Targets, 1, [], PathTrie.Build([]), new() { [_f.Targets.Primary] = [(root, RootTrust.Full)] });
        var rule = Definition(application: exe);

        Assert.Equal("S-03", FirewallLocations.Check(RuleFinding(at: rule), [new(rule.Name, rule, null)], new(index, new OwnershipResolver(index, []), _ => false),
            _f.Fs, _f.World.System.Environment, _f.Normalizer, new ListLogger<FirewallRemovalTests>()));
    }

    [Fact]
    public async Task AC2_NothingElseIsChanged_OnlyReadsAndOneRemove()
    {
        AddRule();
        _fw.Add("Zorbix neighbour", Exe);

        await Run(null, RuleFinding());

        Assert.All(_fw.Calls, c => Assert.Matches("^(Rules$|(Details|Remove):)", c));
        Assert.Single(_fw.Calls, c => c.StartsWith("Remove:", StringComparison.Ordinal));
        Assert.Equal(1, _fw.Count("Zorbix neighbour"));
    }

    // ---- AC-3 ----

    private async Task InterruptedAsync(FirewallRuleData original, bool writeCopy = true)
    {
        var session = _store.OpenSession(Quarantine.QuarantineWorld.Info());
        var bytes = FirewallBackup.Encode(original);
        var handle = session.Plan(new(QuarantineItemKind.FirewallRule, original.Name, QuarantineSlotKind.Firewall, bytes.Length)).Item!;
        if (writeCopy)
        {
            _f.Fs.WriteAllBytesAtomic(handle.SlotPath!, bytes);
        }

        Assert.Equal(QuarantineItemState.Incomplete, (await ItemAsync())!.State);
    }

    [Fact]
    public async Task AC3_ReconcileAfterACrash_GoneWithAValidCopy_IsInQuarantine_AndNothingIsRemoved()
    {
        await InterruptedAsync(FakeFirewall.DataOf(Definition()));

        var later = _f.World.CreateStore();
        await later.ReconcileAsync();

        Assert.Equal(QuarantineItemState.InQuarantine, (await ItemAsync(later))!.State);
        Assert.False(Removed());
        Assert.DoesNotContain(_fw.Calls, c => c.StartsWith("Add:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AC3_ReconcileAfterACrash_StillThere_IsNotRemoved_NoSecondRemove()
    {
        AddRule();
        await InterruptedAsync(_fw.FindData(RuleName)!);

        var later = _f.World.CreateStore();
        await later.ReconcileAsync();

        var item = (await ItemAsync(later))!;
        Assert.Equal(QuarantineItemState.Failed, item.State);
        Assert.Equal(QuarantineReasons.InterruptedNotMoved, item.ReasonCode);
        Assert.False(Removed());
    }

    [Fact]
    public async Task AC3_ReconcileAfterACrash_GoneWithoutACopy_IsNotFound_NeverOfferedForRestore()
    {
        await InterruptedAsync(FakeFirewall.DataOf(Definition()), writeCopy: false);

        var later = _f.World.CreateStore();
        await later.ReconcileAsync();

        var item = (await ItemAsync(later))!;
        Assert.Equal(QuarantineItemState.Failed, item.State);
        Assert.Equal(QuarantineReasons.InterruptedNotFound, item.ReasonCode);
    }

    [Theory]
    [InlineData("listFails")]
    [InlineData("unreadableName")]
    public async Task AC3_ReconcileWhenTheRulesCannotBeRead_ChangesNothing(string how)
    {
        AddRule();
        await InterruptedAsync(_fw.FindData(RuleName)!);
        _fw.Remove(RuleName);
        if (how == "listFails")
        {
            _fw.ListFailure = new SystemIoException(IoErrorKind.AccessDenied, "firewall");
        }
        else
        {
            _fw.AddUnreadable(string.Empty); // an entry without a name could be ours: the absence is not proved
        }

        var later = _f.World.CreateStore();
        await later.ReconcileAsync();

        Assert.Equal(QuarantineItemState.Incomplete, (await ItemAsync(later))!.State);
    }

    [Fact]
    public async Task AC3_CancelBetweenItems_TheNextRuleIsNotTouched()
    {
        AddRule("First rule");
        AddRule("Second rule");
        using var cts = new CancellationTokenSource();
        _fw.OnRemove = _ => cts.Cancel();

        var summary = await Executor().ExecuteAsync(new(_f.Targets, [RuleFinding("First rule"), RuleFinding("Second rule")]), Index(), cancellationToken: cts.Token);

        Assert.True(summary.Cancelled);
        Assert.Equal(RemovalStatus.Quarantined, summary.Items[0].Status);
        Assert.Equal(RemovalStatus.NotExecuted, summary.Items[1].Status);
        Assert.Equal(1, _fw.Count("Second rule"));
        Assert.DoesNotContain("Remove:Second rule", _fw.Calls);
    }

    [Fact]
    public async Task AC3_RuleAlreadyGone_IsAbsent_NothingIsWritten()
    {
        var summary = await Run(null, RuleFinding());

        Assert.Equal(RemovalStatus.AlreadyAbsent, summary.Items[0].Status);
        Assert.Empty(SlotFiles());
        Assert.False(Removed());
    }

    // ---- AC-4 ----

    private async Task<Guid> RemovedAsync()
    {
        AddRule();
        Assert.Equal(RemovalStatus.Quarantined, (await Run(null, RuleFinding())).Items[0].Status);
        return Assert.Single(await _store.EnumerateAsync(Ct)).OperationId;
    }

    private async Task<RestoreSummary> RestoreAsync(Guid operation, ForeignInstallIndex? index = null, bool noIndex = false)
    {
        using var restore = new RestoreExecutor(_store, [Handler()], _f.World.Journal,
            (targets, _) => Task.FromResult<ForeignInstallIndex?>(noIndex ? null : index ?? new(targets, 1, [], PathTrie.Build([]), [])));
        return await restore.RestoreAsync(new(operation), cancellationToken: Ct);
    }

    private void ReplaceCopy(string slot, Func<FirewallRuleData, FirewallRuleData> change) =>
        SlotCopies.Substitute(_f.Fs, slot, FirewallBackup.Encode(change(FirewallBackup.Decode(_f.Fs.ReadAllBytes(slot))!)));

    [Theory]
    [InlineData("otherName", RestoreStatus.Corrupt, "InvalidMetadata")]
    [InlineData("otherCase", RestoreStatus.Corrupt, "InvalidMetadata")]
    [InlineData("nameTaken", RestoreStatus.Conflict, "NameTaken")]
    [InlineData("nameTakenByPolicy", RestoreStatus.Conflict, "NameTaken")]
    [InlineData("nameTakenDisabledOtherCase", RestoreStatus.Conflict, "NameTaken")]
    [InlineData("unreadableName", RestoreStatus.Failed, "CheckFailed")]
    [InlineData("foreignPath", RestoreStatus.Rejected, "ForeignPath")]
    [InlineData("foreignRoot", RestoreStatus.Rejected, "ForeignPath")]
    [InlineData("noIndex", RestoreStatus.Rejected, "ProgramListUnavailable")]
    [InlineData("package", RestoreStatus.Rejected, "CannotRestoreFully")]
    [InlineData("windowsExe", RestoreStatus.Rejected, "WindowsPath")]
    [InlineData("relativeExe", RestoreStatus.Rejected, "InvalidCommand")]
    public async Task AC4_CorruptBusyOrForeign_NothingIsWrittenToTheSystem_TheCopyStays(string change, RestoreStatus status, string reason)
    {
        var operation = await RemovedAsync();
        var slot = SlotFiles().Single();
        ForeignInstallIndex? index = null;
        switch (change)
        {
            case "otherName":
                ReplaceCopy(slot, d => d with { Name = "Zorbix another" });
                break;
            case "otherCase":
                ReplaceCopy(slot, d => d with { Name = d.Name.ToUpperInvariant() });
                break;
            case "relativeExe":
                ReplaceCopy(slot, d => d with { ApplicationName = "x.exe" });
                break;
            case "nameTaken":
                _fw.Add(RuleName, Other);
                break;
            case "nameTakenByPolicy":
                _fw.Add(RuleName, Other, source: FirewallRuleSource.Policy);
                break;
            case "nameTakenDisabledOtherCase":
                _fw.Add(RuleName.ToUpperInvariant() + " ", Other, enabled: false);
                break;
            case "unreadableName":
                _fw.AddUnreadable(string.Empty);
                break;
            case "foreignPath":
                var rival = Rival(Exe);
                index = new(_f.Targets, 1, [rival], PathTrie.Build([rival]), []);
                break;
            case "foreignRoot":
                var owner = Rival(Exe, App);
                index = new(_f.Targets, 1, [owner], PathTrie.Build([owner]), []);
                break;
            case "package":
                ReplaceCopy(slot, d => d with { Description = null, Grouping = null, LocalAppPackageId = "S-1-15-2-1" });
                break;
            case "windowsExe":
                ReplaceCopy(slot, d => d with { ApplicationName = @"C:\Windows\x.exe" });
                break;
            default:
                break;
        }

        var restored = await RestoreAsync(operation, index, noIndex: change == "noIndex");

        var outcome = Assert.Single(restored.Items).Outcome;
        Assert.Equal((status, reason), (outcome.Status, outcome.Reason));
        Assert.DoesNotContain(_fw.Calls, c => c.StartsWith("Add:", StringComparison.Ordinal));
        Assert.Equal(change.StartsWith("nameTaken", StringComparison.Ordinal) ? 1 : 0, _fw.Count(RuleName)); // only the busy name, nothing created
        Assert.Equal(QuarantineItemState.InQuarantine, (await ItemAsync())!.State);
    }

    [Theory]
    [MemberData(nameof(SlotCopies.Spoiled), MemberType = typeof(SlotCopies))]
    public async Task AC4_SpoiledCopy_NothingIsWrittenToTheSystem(string how, RestoreStatus status, string reason)
    {
        var operation = await RemovedAsync();
        SlotCopies.Spoil(_f.Fs, SlotFiles().Single(), how);

        var outcome = Assert.Single((await RestoreAsync(operation)).Items).Outcome;

        Assert.Equal((status, reason), (outcome.Status, outcome.Reason));
        Assert.DoesNotContain(_fw.Calls, c => c.StartsWith("Add:", StringComparison.Ordinal));
        Assert.Equal(QuarantineItemState.InQuarantine, (await ItemAsync())!.State);
        Assert.Equal(0, _fw.Count(RuleName));
    }

    [Fact]
    public async Task AC4_RecordTheRemovalNeverWrites_IsNeitherRestoredNorReconciled()
    {
        await RemovedAsync();

        await SlotCopies.AssertOnlyOursAreUsedAsync((await ItemAsync())!, _store, Handler(), new FirewallReconcileRule(_fw, _f.World.System.Environment), _f);

        Assert.DoesNotContain(_fw.Calls, c => c.StartsWith("Add:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AC4_PartialFailureAfterTheCreate_IsReported_TheRuleIsNotRemovedAndNoFalseSuccess()
    {
        var operation = await RemovedAsync();
        _fw.AfterAdd = d => d with { Enabled = true };
        var removesBefore = _fw.Calls.Count(c => c.StartsWith("Remove:", StringComparison.Ordinal));

        var restored = await RestoreAsync(operation);

        var outcome = Assert.Single(restored.Items).Outcome;
        Assert.Equal((RestoreStatus.Partial, "SettingsDiffer"), (outcome.Status, outcome.Reason));
        Assert.Equal([nameof(FirewallRuleData.Enabled)], outcome.Details);
        Assert.Equal(1, _fw.Count(RuleName));
        Assert.Equal(removesBefore, _fw.Calls.Count(c => c.StartsWith("Remove:", StringComparison.Ordinal)));
        Assert.NotEqual(QuarantineItemState.Restored, (await ItemAsync())!.State);
        // S-18: no false success in the journal
        Assert.DoesNotContain(_f.World.Journal.Entries, e => e.Kind == JournalActionKind.Restored && e.Result == JournalResult.Ok && e.Target?.Type == JournalTargetType.FirewallRule);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AC1_TheProgramIsGone_TheTypicalLeftover_IsRemovedAndRestoredAsItWas(bool goneOnlyAtRestore)
    {
        // A native uninstaller deleted the exe and left the rule: a rule starts nothing, so a missing program is no reason to refuse (FR-1).
        AddRule();
        if (!goneOnlyAtRestore)
        {
            _f.Fs.DeleteFile(Exe);
        }

        var original = _fw.FindData(RuleName)!;
        Assert.Equal(RemovalStatus.Quarantined, (await Run(null, RuleFinding())).Items[0].Status);
        if (goneOnlyAtRestore)
        {
            _f.Fs.DeleteFile(Exe);
        }

        var restored = await RestoreAsync(Assert.Single(await _store.EnumerateAsync(Ct)).OperationId);

        Assert.Equal(RestoreStatus.Restored, Assert.Single(restored.Items).Outcome.Status);
        Assert.Equal(original.ApplicationName, _fw.FindData(RuleName)!.ApplicationName);
    }

    [Fact]
    public async Task R12_ATwinAppearsInsideTheRemove_PlatformAnswersAmbiguous_NothingIsRemoved_OutcomeFailed()
    {
        AddRule();
        _fw.OnRemove = name => _fw.Add(name, Exe, FirewallDirection.In); // after the last read, before the platform counts

        var summary = await Run(null, RuleFinding());

        Assert.Equal((RemovalStatus.Failed, "ObjectChanged"), At(summary, 0));
        Assert.Equal(2, _fw.Count(RuleName));
        Assert.Equal(QuarantineItemState.Failed, (await ItemAsync())!.State);
    }

    [Fact]
    public async Task R12_DuplicateAfterTheAdd_IsPartial_NothingIsRemoved()
    {
        var operation = await RemovedAsync();
        _fw.DuplicateAfterAdd = true;

        var restored = await RestoreAsync(operation);

        var outcome = Assert.Single(restored.Items).Outcome;
        Assert.Equal(RestoreStatus.Partial, outcome.Status);
        Assert.Equal(["Duplicate"], outcome.Details);
        Assert.Equal(2, _fw.Count(RuleName));
    }

    [Fact]
    public async Task R13_ReadBackFailsAfterTheCreate_IsPartialNotFailed_NothingIsRemoved()
    {
        var operation = await RemovedAsync();
        _fw.OnDetails = (_, _) => throw new SystemIoException(IoErrorKind.AccessDenied, RuleName, "read");

        var restored = await RestoreAsync(operation);

        var outcome = Assert.Single(restored.Items).Outcome;
        Assert.Equal((RestoreStatus.Partial, "CreateNotConfirmed"), (outcome.Status, outcome.Reason));
        Assert.Equal(1, _fw.Count(RuleName));
        Assert.NotEqual(QuarantineItemState.Restored, (await ItemAsync())!.State);
    }

    [Fact]
    public async Task AC4_OnlyCreatesOneRule_NeverChangesAnotherOne()
    {
        var operation = await RemovedAsync();
        _fw.Add("Zorbix neighbour", Exe);

        await RestoreAsync(operation);

        Assert.Equal([$"Add:{RuleName}"], _fw.Calls.Where(c => c.StartsWith("Add:", StringComparison.Ordinal)));
        Assert.All(_fw.Calls, c => Assert.Matches("^(Rules$|(Details|Remove|Add):)", c));
        Assert.Equal(1, _fw.Count("Zorbix neighbour"));
    }

    [Fact]
    public async Task AC4_ExeIsALinkNow_RestoreIsRejected_NothingIsCreated()
    {
        var operation = await RemovedAsync();
        _f.Fs.AddDirectory(@"C:\Elsewhere");
        _f.Fs.ReplaceWithJunction(App, @"C:\Elsewhere");

        var restored = await RestoreAsync(operation);

        Assert.Equal(RestoreStatus.Rejected, Assert.Single(restored.Items).Outcome.Status);
        Assert.DoesNotContain(_fw.Calls, c => c.StartsWith("Add:", StringComparison.Ordinal));
        Assert.Equal(0, _fw.Count(RuleName));
    }

    // ---- contracts ----

    [Fact]
    public void Backup_RoundTripsEveryParameter_RejectsDamageAndForeignSchema_AndFindsTheDifferences()
    {
        var data = FakeFirewall.DataOf(Definition()) with { Interfaces = ["Ethernet", "Wi-Fi"], IcmpTypesAndCodes = "8:*", Grouping = "Zorbix", EdgeTraversalOptions = 1 };
        var bytes = FirewallBackup.Encode(data);

        Assert.True(FirewallBackup.Matches(bytes, data));
        Assert.Equal(data.Interfaces, FirewallBackup.Decode(bytes)!.Interfaces);
        Assert.Equal(data.Grouping, FirewallBackup.Decode(bytes)!.Grouping);
        Assert.Null(FirewallBackup.Decode(bytes.AsSpan(0, bytes.Length - 5)));
        Assert.Null(FirewallBackup.Decode(System.Text.Encoding.UTF8.GetBytes("{\"Schema\":2,\"Rule\":null}")));
        Assert.Null(FirewallBackup.Decode(System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(bytes).Replace("\"Schema\": 1", "\"Schema\": 1, \"Extra\": 1", StringComparison.Ordinal))));
        Assert.Empty(FirewallBackup.Differences(data, FirewallBackup.Decode(bytes)!));
        Assert.Equal(["Enabled", "Profiles"], FirewallBackup.Differences(data, data with { Enabled = !data.Enabled, Profiles = 4 }));
    }

    [Fact]
    public void RestoreRefusal_PackageOwnerAuthorizedUsersFlagsUnplainNamesAndUnreadable_CannotBeRecreated()
    {
        var plain = FakeFirewall.DataOf(Definition());
        Assert.Null(FirewallBackup.RestoreRefusal(plain, []));
        Assert.Equal("CannotRestoreFully", FirewallBackup.RestoreRefusal(plain, ["Protocol"]));
        Assert.Equal("CannotRestoreFully", FirewallBackup.RestoreRefusal(plain with { LocalAppPackageId = "S-1" }, []));
        Assert.Equal("CannotRestoreFully", FirewallBackup.RestoreRefusal(plain with { LocalUserOwner = "S-1" }, []));
        Assert.Equal("CannotRestoreFully", FirewallBackup.RestoreRefusal(plain with { RemoteMachineAuthorizedList = "D:" }, []));
        Assert.Equal("CannotRestoreFully", FirewallBackup.RestoreRefusal(plain with { SecureFlags = 2 }, []));
        Assert.Equal("CannotRestoreFully", FirewallBackup.RestoreRefusal(plain with { Name = "@FirewallAPI.dll,-1" }, []));
        Assert.Equal("CannotRestoreFully", FirewallBackup.RestoreRefusal(plain with { Name = " padded" }, []));
        Assert.Equal("CannotRestoreFully", FirewallBackup.RestoreRefusal(plain with { ApplicationName = null }, []));
    }
}
