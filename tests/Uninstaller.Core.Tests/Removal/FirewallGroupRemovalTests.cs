using System.Collections.Immutable;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Removal.RemovalFixture;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>P-105: several rules of one name (the "allow access" dialog of Windows) on the real executors with fakes only (S-17).</summary>
public sealed class FirewallGroupRemovalTests
{
    private const string Name = "zorbix.exe";
    private const string Other = @"C:\Other\other.exe";

    private readonly RemovalFixture _f = new();
    private readonly FakeFirewall _fw = new();
    private readonly QuarantineStore _store;

    public FirewallGroupRemovalTests()
    {
        _f.Fs.AddFile(Exe, "exe");
        _f.World.Rules.Add(new FirewallReconcileRule(_fw, _f.World.System.Environment));
        _store = _f.World.CreateStore();
    }

    private static FirewallRuleDefinition Rule(int profiles) =>
        new(Name, null, Exe, null, FirewallDirection.In, true, true, profiles, FirewallRuleSource.Local);

    /// <summary>TCP and UDP for two profiles: the twins differ in the protocol only, which the definition does not carry.</summary>
    private static readonly (int Profiles, int Protocol)[] Four = [(2, 6), (2, 17), (4, 6), (4, 17)];

    private void AddFour()
    {
        foreach (var (profiles, protocol) in Four)
        {
            _fw.Add(Rule(profiles), FakeFirewall.DataOf(Rule(profiles)) with { Protocol = protocol });
        }
    }

    private IReadOnlyList<string> Live() =>
        [.. _fw.GetRuleDetailsAsync(Name, Ct).GetAwaiter().GetResult().Rules.Select(r => $"{r.Data.Profiles}/{r.Data.Protocol}").Order(StringComparer.Ordinal)];

    private static readonly string[] All = ["2/17", "2/6", "4/17", "4/6"];

    private Finding Found(params FirewallRuleDefinition[] rules)
    {
        var first = rules[0];
        List<KeyValuePair<string, string>> data =
        [
            new(EvidenceDataKeys.Exe, Exe),
            new(EvidenceDataKeys.Binding, EvidenceDataKeys.BindingCommand),
            new(EvidenceDataKeys.FirewallApplication, first.ApplicationName!),
            new(EvidenceDataKeys.FirewallDirection, FirewallLocations.DirectionText(first.Direction)),
            new(EvidenceDataKeys.FirewallAction, FirewallLocations.ActionText(first.Allow)),
            new(EvidenceDataKeys.FirewallProfiles, FirewallLocations.ProfilesText(first.Profiles)),
            new(EvidenceDataKeys.FirewallEnabled, FirewallLocations.EnabledText(first.Enabled)),
            new(EvidenceDataKeys.FirewallRules, FirewallLocations.ProofSet(rules.Select(FirewallLocations.ProofText))),
        ];
        var evidence = new Evidence(EvidenceKind.FirewallApplication, Confidence.High, _f.Targets.Primary.Program, $"firewall:{Name}", data);
        return Finding.Create(new Candidate(new FirewallRuleTarget(Name), FindingGroup.Firewall, [evidence]), _f.Targets.Primary, _f.Targets);
    }

    private Finding FoundFour() => Found(Rule(2), Rule(2), Rule(4), Rule(4));

    private FirewallRemovalHandler Handler() =>
        new(_fw, _f.Fs, _f.World.System.Environment, _f.Normalizer, new ListLogger<FirewallRemovalHandler>());

    private ForeignInstallIndex Index()
    {
        var root = new AnchorRoot(_f.Normalizer.Normalize(App, PathInputKind.Literal).Value!, AnchorRootSource.InstallLocation);
        return new(_f.Targets, 1, [], PathTrie.Build([]), new() { [_f.Targets.Primary] = [(root, RootTrust.Full)] });
    }

    private Task<RemovalSummary> Run(Finding finding) =>
        new RemovalExecutor(_f.Fs, _f.Registry, _f.World.System.Environment, _f.Normalizer, _f.Guard, _store, _f.World.Journal, [Handler()],
            new ListLogger<RemovalExecutor>()).ExecuteAsync(new(_f.Targets, [finding]), Index(), cancellationToken: Ct);

    private async Task<RestoreOutcome> RestoreAsync()
    {
        var operation = Assert.Single(await _store.EnumerateAsync(Ct)).OperationId;
        using var restore = new RestoreExecutor(_store, [Handler()], _f.World.Journal,
            (targets, _) => Task.FromResult<ForeignInstallIndex?>(new(targets, 1, [], PathTrie.Build([]), [])));
        return Assert.Single((await restore.RestoreAsync(new(operation), cancellationToken: Ct)).Items).Outcome;
    }

    private async Task<QuarantineItem> ItemAsync(QuarantineStore? store = null) =>
        Assert.Single((await (store ?? _store).EnumerateAsync(Ct)).SelectMany(r => r.Parts).SelectMany(p => p.Items));

    private byte[] Slot(QuarantineItem item) => _f.Fs.ReadAllBytes(SlotCopy.PathOf(item));

    private int Calls(string prefix) => _fw.Calls.Count(c => c.StartsWith(prefix, StringComparison.Ordinal));

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task FourRules_AllCopiedBeforeTheFirstRemove_AllGo_AllComeBack(bool last, bool all)
    {
        AddFour();
        _fw.Add("neighbour", Exe);
        (_fw.RemoveLast, _fw.RemoveTakesAll) = (last, all);
        var copiedBeforeFirst = -1;
        _fw.OnRemove = _ =>
        {
            if (copiedBeforeFirst < 0)
            {
                copiedBeforeFirst = FirewallBackup.DecodeAll(Slot(ItemAsync().GetAwaiter().GetResult()))!.Length;
            }
        };

        var summary = await Run(FoundFour());

        Assert.Equal(RemovalStatus.Quarantined, summary.Items[0].Status);
        Assert.Equal(4, copiedBeforeFirst);
        Assert.Equal(all ? 1 : 4, Calls("Remove:"));
        Assert.Equal(0, _fw.Count(Name));
        Assert.Equal(1, _fw.Count("neighbour"));
        var item = await ItemAsync();
        Assert.Equal(QuarantineItemState.InQuarantine, item.State);
        Assert.Equal("4", item.Data["rules"]);

        Assert.Equal(RestoreStatus.Restored, (await RestoreAsync()).Status);
        Assert.Equal(All, Live());
        Assert.Equal(QuarantineItemState.Restored, (await ItemAsync()).State);
    }

    [Theory]
    [InlineData("foreignExe", "ObjectChanged")]
    [InlineData("policy", "ObjectChanged")]
    [InlineData("oneMore", "ObjectChanged")]
    [InlineData("unreadable", "AccessDenied")] // the details of the set cannot be read
    [InlineData("owner", "CannotRestoreFully")]
    public async Task OneRuleOfTheNameIsNotProved_NothingIsRemovedOrWritten(string change, string reason)
    {
        AddFour();
        var finding = FoundFour();
        switch (change)
        {
            case "foreignExe":
                _fw.Add(Name, Other);
                break;
            case "policy":
                _fw.Add(Name, Exe, source: FirewallRuleSource.Policy);
                break;
            case "oneMore":
                _fw.Add(Name, Exe, profiles: 2);
                break;
            case "unreadable":
                _fw.AddUnreadable(Name);
                break;
            default:
                _fw.ChangeData(Name, d => d with { LocalUserOwner = "S-1-5-21-1-2-3-1001" });
                break;
        }

        var summary = await Run(finding);

        Assert.Equal((change == "unreadable" ? RemovalStatus.Failed : RemovalStatus.Skipped, reason), (summary.Items[0].Status, summary.Items[0].ReasonCode));
        Assert.Equal(0, Calls("Remove:"));
        Assert.Empty((await _store.EnumerateAsync(Ct)).SelectMany(r => r.Parts).SelectMany(p => p.Items));
    }

    [Theory]
    [InlineData("foreignAppears")]
    [InlineData("error")]
    [InlineData("policyTwinAppears")]
    public async Task TroubleAfterTheFirstRemove_Stops_PartlyRemoved_AllStaysRestorable(string how)
    {
        AddFour();
        var removes = 0;
        _fw.OnRemove = _ =>
        {
            removes++;
            if (how == "error" && removes == 2)
            {
                _fw.RemoveFailure = IoErrorKind.AccessDenied;
            }
            else if (how != "error" && removes == 2) // the hook runs before the count of the platform
            {
                _fw.Add(Name, how == "foreignAppears" ? Other : Exe, source: how == "foreignAppears" ? FirewallRuleSource.Local : FirewallRuleSource.Policy);
            }
        };

        var summary = await Run(FoundFour());

        Assert.Equal((RemovalStatus.Failed, QuarantineReasons.FirewallPartiallyRemoved), (summary.Items[0].Status, summary.Items[0].ReasonCode));
        Assert.Equal(2, removes); // nothing more after the trouble
        var item = await ItemAsync();
        Assert.Equal(QuarantineItemState.PartiallyDeleted, item.State);
        Assert.Equal(4, FirewallBackup.DecodeAll(Slot(item))!.Length);

        var outcome = await RestoreAsync();
        if (how == "error")
        {
            Assert.Equal(RestoreStatus.Restored, outcome.Status); // only the missing one is created
            Assert.Equal(1, Calls("Add:"));
            Assert.Equal(All, Live());
        }
        else
        {
            Assert.Equal((RestoreStatus.Conflict, "NameTaken"), (outcome.Status, outcome.Reason));
            Assert.Equal(0, Calls("Add:"));
        }
    }

    [Fact]
    public async Task RemoveDoesNothing_OrFailsAtOnce_IsFailedNotPartial()
    {
        AddFour();
        _fw.RemoveDoesNothing = true;

        var summary = await Run(FoundFour());

        Assert.Equal((RemovalStatus.Failed, "DeleteFailed"), (summary.Items[0].Status, summary.Items[0].ReasonCode));
        Assert.Equal(1, Calls("Remove:"));
        Assert.Equal(QuarantineItemState.Failed, (await ItemAsync()).State);
        Assert.Equal(All, Live());
    }

    [Theory]
    [InlineData(0, QuarantineItemState.Failed)]
    [InlineData(2, QuarantineItemState.PartiallyDeleted)]
    [InlineData(4, QuarantineItemState.InQuarantine)]
    public async Task InterruptedInTheMiddle_IsJudgedRuleByRule(int removed, QuarantineItemState state)
    {
        AddFour();
        var rules = (await _fw.GetRuleDetailsAsync(Name, Ct)).Rules.Select(r => r.Data).ToList();
        var session = _store.OpenSession(Quarantine.QuarantineWorld.Info());
        var bytes = FirewallBackup.EncodeAll(rules);
        var handle = session.Plan(new(QuarantineItemKind.FirewallRule, Name, QuarantineSlotKind.Firewall, bytes.Length)).Item!;
        _f.Fs.WriteAllBytesAtomic(handle.SlotPath!, bytes);
        for (var i = 0; i < removed; i++)
        {
            await _fw.RemoveAsync(Name, 4 - i, Ct);
        }

        var later = _f.World.CreateStore();
        await later.ReconcileAsync();

        Assert.Equal(state, (await ItemAsync(later)).State);
        Assert.Equal(removed, Calls("Remove:")); // the reconciliation removed nothing
        Assert.Equal(0, Calls("Add:"));
        if (removed > 0)
        {
            Assert.Equal(RestoreStatus.Restored, (await RestoreAsync()).Status);
            Assert.Equal(All, Live());
        }
    }

    [Fact]
    public async Task RemoveFailsAtOnce_IsFailedNotPartial()
    {
        AddFour();
        _fw.RemoveFailure = IoErrorKind.AccessDenied;

        var summary = await Run(FoundFour());

        Assert.Equal((RemovalStatus.Failed, "AccessDenied"), (summary.Items[0].Status, summary.Items[0].ReasonCode));
        Assert.Equal(QuarantineItemState.Failed, (await ItemAsync()).State);
        Assert.Equal(All, Live());
    }

    /// <summary>A rule that cannot be read in full differs from the copy in bytes; it is still there, not "gone".</summary>
    [Fact]
    public async Task TheRuleLeftCannotBeRead_NothingIsReportedAsRemoved_AndTheReconciliationWaits()
    {
        _fw.Add(Rule(2)).Add(Rule(2), FakeFirewall.DataOf(Rule(2)) with { Protocol = 17 });
        _fw.RemoveLast = true;
        _fw.OnRemove = _ => _fw.MarkUnreadableProperties(Name, "LocalPorts").ChangeData(Name, d => d with { LocalPorts = null });

        var summary = await Run(Found(Rule(2), Rule(2)));

        Assert.Equal((RemovalStatus.Failed, "CheckFailed"), (summary.Items[0].Status, summary.Items[0].ReasonCode));
        Assert.Equal(1, _fw.Count(Name));
        Assert.Equal(QuarantineItemState.Incomplete, (await ItemAsync()).State);

        var later = _f.World.CreateStore();
        await later.ReconcileAsync();

        Assert.Equal(QuarantineItemState.Incomplete, (await ItemAsync(later)).State);
    }

    [Fact]
    public async Task RestoreFailsInTheMiddle_IsPartial_TheNextTryAddsTheRest_NothingIsDeleted()
    {
        AddFour();
        await Run(FoundFour());
        var removes = Calls("Remove:");
        _fw.OnAdd = number =>
        {
            if (number == 3)
            {
                throw new SystemIoException(IoErrorKind.AccessDenied, Name);
            }
        };

        Assert.Equal(RestoreStatus.Partial, (await RestoreAsync()).Status);
        Assert.Equal(2, _fw.Count(Name));
        Assert.Equal(QuarantineItemState.PartiallyDeleted, (await ItemAsync()).State); // the copy is now protected

        _fw.OnAdd = null;
        Assert.Equal(RestoreStatus.Restored, (await RestoreAsync()).Status);
        Assert.Equal(All, Live());
        Assert.Equal(removes, Calls("Remove:"));
    }

    /// <summary>S1-1: the source is told by name for all rules at once; it never proves that a rule is gone.</summary>
    [Theory]
    [InlineData("storesUnreadable", false)]
    [InlineData("storesUnreadable", true)]
    [InlineData("policy", false)]
    [InlineData("policy", true)]
    public async Task TheSourceChangesForTheWholeName_NothingIsReportedAsInQuarantine_AndTheCopyIsNeverErased(string how, bool permanent)
    {
        AddFour();
        var removes = 0;
        _fw.OnRemove = _ =>
        {
            if (++removes == 2)
            {
                if (how == "policy")
                {
                    _fw.Add(Name, Exe, source: FirewallRuleSource.Policy);
                }
                else
                {
                    _fw.StoresUnreadable = true;
                }
            }
        };
        var finding = FoundFour();
        var plan = permanent
            ? new RemovalPlan(_f.Targets, [finding], QuarantineMode.PermanentByUserChoice)
            {
                Consent = PermanentDeleteGate.TryConsent([finding], PermanentDeleteGate.Assess([finding], true),
                    PermanentDeleteGate.CaptureIdentities([finding], _f.Fs)),
            }
            : new RemovalPlan(_f.Targets, [finding]);

        var summary = await new RemovalExecutor(_f.Fs, _f.Registry, _f.World.System.Environment, _f.Normalizer, _f.Guard, _store,
            _f.World.Journal, [Handler()], new ListLogger<RemovalExecutor>()).ExecuteAsync(plan, Index(), cancellationToken: Ct);

        Assert.Equal(RemovalStatus.Failed, summary.Items[0].Status);
        Assert.True(_fw.Count(Name) > 0);
        var item = await ItemAsync();
        Assert.Equal(how == "policy" ? QuarantineItemState.PartiallyDeleted : QuarantineItemState.Incomplete, item.State);
        Assert.Equal(4, FirewallBackup.DecodeAll(Slot(item))!.Length);
    }

    [Theory]
    [InlineData("storesUnreadable", 0, QuarantineItemState.Incomplete)]
    [InlineData("storesUnreadable", 2, QuarantineItemState.Incomplete)]
    [InlineData("policy", 0, QuarantineItemState.PartiallyDeleted)]
    [InlineData("policy", 2, QuarantineItemState.PartiallyDeleted)]
    public async Task Reconcile_WhenTheSourceIsNotLocal_NeverSaysInQuarantine(string how, int removed, QuarantineItemState state)
    {
        AddFour();
        var rules = (await _fw.GetRuleDetailsAsync(Name, Ct)).Rules.Select(r => r.Data).ToList();
        var session = _store.OpenSession(Quarantine.QuarantineWorld.Info());
        var bytes = FirewallBackup.EncodeAll(rules);
        var handle = session.Plan(new(QuarantineItemKind.FirewallRule, Name, QuarantineSlotKind.Firewall, bytes.Length)).Item!;
        _f.Fs.WriteAllBytesAtomic(handle.SlotPath!, bytes);
        for (var i = 0; i < removed; i++)
        {
            await _fw.RemoveAsync(Name, 4 - i, Ct);
        }

        if (how == "policy")
        {
            _fw.Add(Name, Exe, source: FirewallRuleSource.Policy);
        }
        else
        {
            _fw.StoresUnreadable = true;
        }

        var later = _f.World.CreateStore();
        await later.ReconcileAsync();

        Assert.Equal(state, (await ItemAsync(later)).State);
    }

    /// <summary>P-106 (review R2-1): all rules are there again, one differs - not "only some were removed".</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the record was "partly removed" before this restore
    public async Task ARuleComesBackDifferent_TheOthersAreStillCreated_AndTheRecordCanBeCleared(bool partly)
    {
        AddFour();
        var removes = 0;
        if (partly)
        {
            _fw.OnRemove = _ => _fw.RemoveFailure = ++removes == 2 ? IoErrorKind.AccessDenied : null;
        }

        await Run(FoundFour());
        (_fw.OnRemove, _fw.RemoveFailure) = (null, null);
        var first = true;
        _fw.AfterAdd = d =>
        {
            var changed = first ? d with { Grouping = "other" } : d;
            first = false;
            return changed;
        };

        var outcome = await RestoreAsync();

        Assert.Equal((RestoreStatus.Partial, "SettingsDiffer"), (outcome.Status, outcome.Reason));
        Assert.Equal(["Grouping"], outcome.Details);
        Assert.Equal(4, _fw.Count(Name));
        var item = await ItemAsync();
        Assert.Equal((QuarantineItemState.InQuarantine, null), (item.State, item.ReasonCode));
    }

    /// <summary>The number is right, but one rule is a twin of another: a rule is lost, the copy stays protected.</summary>
    [Fact]
    public async Task ARuleComesBackAsATwinOfAnother_TheCopyStaysProtected()
    {
        AddFour();
        await Run(FoundFour());
        var first = true;
        _fw.AfterAdd = d =>
        {
            var changed = first ? d with { Protocol = d.Protocol == 6 ? 17 : 6 } : d;
            first = false;
            return changed;
        };

        Assert.Equal(RestoreStatus.Partial, (await RestoreAsync()).Status);
        Assert.Equal(4, _fw.Count(Name));
        Assert.Equal(QuarantineItemState.PartiallyDeleted, (await ItemAsync()).State);
    }

    /// <summary>P-106 S1-1: the number matches only thanks to a rule of someone else, one of the copy was never created.</summary>
    [Theory]
    [InlineData("foreign", false)]
    [InlineData("changedTwin", false)]
    [InlineData("foreign", true)] // the record was "partly removed" before this restore
    public async Task ARuleAppearsAndOneIsNeverCreated_TheCopyStaysProtected(string what, bool partly)
    {
        AddFour();
        var removes = 0;
        if (partly)
        {
            _fw.OnRemove = _ => _fw.RemoveFailure = ++removes == 3 ? IoErrorKind.AccessDenied : null;
        }

        await Run(FoundFour());
        (_fw.OnRemove, _fw.RemoveFailure) = (null, null);
        var createdBeforeIt = partly ? 1 : 3; // two or four rules are missing: the last one is left out
        var adds = 0;
        _fw.OnAdd = number => adds = number;
        var done = false;
        _fw.OnDetails = (_, _) =>
        {
            if (adds == createdBeforeIt && !done)
            {
                done = true;
                var data = what == "foreign"
                    ? FakeFirewall.DataOf(Rule(1)) with { Protocol = 1 }
                    : FakeFirewall.DataOf(Rule(2)) with { Protocol = 6, Grouping = "x" };
                _fw.Add(Rule(data.Profiles), data);
            }
        };

        var outcome = await RestoreAsync();

        Assert.Equal(RestoreStatus.Partial, outcome.Status);
        Assert.Equal(createdBeforeIt, adds);
        Assert.Equal(4, _fw.Count(Name));
        Assert.Equal(QuarantineItemState.PartiallyDeleted, (await ItemAsync()).State);
    }

    [Fact]
    public async Task AnEmptyTextComesBackAsNone_IsNotADifference()
    {
        foreach (var protocol in new[] { 6, 17 })
        {
            _fw.Add(Rule(2), FakeFirewall.DataOf(Rule(2)) with { Protocol = protocol, Grouping = "" });
        }

        await Run(Found(Rule(2), Rule(2)));
        _fw.AfterAdd = d => d with { Grouping = null };

        Assert.Equal(RestoreStatus.Restored, (await RestoreAsync()).Status);
        Assert.Equal(2, _fw.Count(Name));
    }

    [Fact]
    public async Task AddReplacesARuleOfTheName_IsRefusedHonestly_EveryTime_TheCopyStaysWhole()
    {
        AddFour();
        await Run(FoundFour());
        _fw.AddReplaces = true;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var outcome = await RestoreAsync();

            Assert.Equal(RestoreStatus.Partial, outcome.Status);
            Assert.Equal(["Missing"], outcome.Details);
            Assert.Equal(1, _fw.Count(Name));
            var item = await ItemAsync();
            Assert.Equal(QuarantineItemState.PartiallyDeleted, item.State);
            Assert.Equal(4, FirewallBackup.DecodeAll(Slot(item))!.Length);
        }
    }

    [Fact]
    public async Task PartlyRemoved_ThenAddReplaces_IsPartialAndRepeatable_TheCopyStaysWhole()
    {
        AddFour();
        var removes = 0;
        _fw.OnRemove = _ => _fw.RemoveFailure = ++removes == 2 ? IoErrorKind.AccessDenied : null;
        await Run(FoundFour());
        (_fw.OnRemove, _fw.RemoveFailure) = (null, null);
        Assert.Equal(3, _fw.Count(Name));
        _fw.AddReplaces = true;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var outcome = await RestoreAsync();

            Assert.Equal(RestoreStatus.Partial, outcome.Status);
            Assert.Equal(["Missing"], outcome.Details);
            var item = await ItemAsync();
            Assert.Equal(QuarantineItemState.PartiallyDeleted, item.State);
            Assert.Equal(4, FirewallBackup.DecodeAll(Slot(item))!.Length);
        }
    }

    [Fact]
    public async Task TheWholeSetIsAlreadyBack_RestoreSucceedsWithoutAdding()
    {
        AddFour();
        await Run(FoundFour());
        AddFour();

        Assert.Equal(RestoreStatus.Restored, (await RestoreAsync()).Status);
        Assert.Equal(0, Calls("Add:"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Requarantine_TakesTheWholeSet_AndOnlyIt(bool changed)
    {
        AddFour();
        await Run(FoundFour());
        await RestoreAsync();
        if (changed)
        {
            _fw.Add(Name, Exe);
        }

        var item = await ItemAsync();
        var anchors = Substitute.For<IAnchorService>();
        anchors.BuildForeignOnlyIndexAsync(Arg.Any<CatalogSnapshot>(), Arg.Any<CancellationToken>()).Returns(_ =>
            new ForeignInstallIndex(new RemovalTargets(new ProgramId("search:any"), []), 1, [], PathTrie.Build([]), []));
        anchors.CaptureTargetsAsync(Arg.Any<CatalogSnapshot>(), Arg.Any<ProgramId>(), Arg.Any<IReadOnlyList<ProgramId>>(),
            Arg.Any<CancellationToken>()).Returns(c => new RemovalTargets(c.ArgAt<ProgramId>(1), []));
        var catalog = Substitute.For<ICatalogRefresh>();
        catalog.RefreshAsync(Arg.Any<CancellationToken>()).Returns(_ => new CatalogSnapshot(1, [], ImmutableDictionary<string, SourceStatus>.Empty));
        using var executor = new RequarantineExecutor(_store, new FakeServiceManager(), new FakeTaskScheduler(), _fw, _f.World.Journal,
            anchors, catalog, _f.Normalizer, NullLogger<RequarantineExecutor>.Instance);
        var summary = await executor.RunAsync(new(item.OperationId, null), cancellationToken: Ct);

        var result = Assert.Single(summary.Items);
        Assert.Equal(changed ? RemovalStatus.Skipped : RemovalStatus.Quarantined, result.Status);
        Assert.Equal(changed ? 5 : 0, _fw.Count(Name));
    }

    [Fact]
    public async Task MoreRulesThanTheLimit_AreRefused()
    {
        var rules = Enumerable.Repeat(Rule(2), FirewallRuleDetailsRead.MaxRulesPerName + 1).ToArray();
        foreach (var rule in rules)
        {
            _fw.Add(rule);
        }

        var summary = await Run(Found(rules));

        Assert.Equal(RemovalStatus.Skipped, summary.Items[0].Status);
        Assert.Equal(0, Calls("Remove:"));
    }

    [Fact]
    public void Backup_GroupIsCanonical_OneRuleStaysSchema1_BrokenGroupsAreRejected()
    {
        var a = FakeFirewall.DataOf(Rule(2));
        var b = a with { Protocol = 17 };

        Assert.Equal(FirewallBackup.Encode(a), FirewallBackup.EncodeAll([a]));
        Assert.Equal(FirewallBackup.EncodeAll([a, b]), FirewallBackup.EncodeAll([b, a]));
        Assert.Equal(2, FirewallBackup.DecodeAll(FirewallBackup.EncodeAll([a, b]))!.Length);
        Assert.Null(FirewallBackup.Decode(FirewallBackup.EncodeAll([a, b]))); // what version 1.0.10 does: not a copy it can restore
        Assert.Null(FirewallBackup.DecodeAll(FirewallBackup.EncodeAll([a, b with { Name = "another" }])));
        Assert.Null(FirewallBackup.DecodeAll(FirewallBackup.EncodeAll([.. Enumerable.Repeat(a, FirewallRuleDetailsRead.MaxRulesPerName + 1)])));
        Assert.Null(FirewallBackup.DecodeAll(System.Text.Encoding.UTF8.GetBytes("{\"Schema\":2,\"Rules\":[null,null]}")));
        Assert.Null(FirewallBackup.DecodeAll(System.Text.Encoding.UTF8.GetBytes("{\"Schema\":2,\"Rule\":null}")));
    }
}
