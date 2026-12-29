using System.Diagnostics;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Scanning.Providers;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Scanning.Providers;

/// <summary>F-037 through the scanner on fakes (S-17): local firewall rules that name the program's own file, addressed by a unique name.</summary>
public sealed class FirewallLeftoverProviderTests
{
    private const string Root = @"C:\Program Files\Zorbix";
    private const string Exe = Root + @"\zorbix.exe";

    private static ScanWorld NewWorld(string id = "z", string name = "Zorbix", string root = Root, string exe = Exe)
    {
        var world = new ScanWorld();
        world.Anchors.Files.AddFile(exe);
        world.Anchors.Add(id, name, root, icon: exe);
        return world;
    }

    private static FirewallLeftoverProvider Provider(ScanWorld world, FakeFirewall firewall) =>
        new(firewall, world.Anchors.System.FileSystem, world.Anchors.System.Environment, world.Anchors.Normalizer, new ListLogger<FirewallLeftoverProvider>());

    private static List<string> Names(ScanResult result, FindingGroup group = FindingGroup.Firewall) =>
        [.. ScanWorld.All(result).Where(f => f.Group == group).Select(f => ((FirewallRuleTarget)f.Target).RuleId).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task AC01_InboundAllowAndDisabledOutboundBlock_TwoDistinctFindings_SelectedByGeneralRules()
    {
        using var world = NewWorld();
        var firewall = new FakeFirewall()
            .Add("Zorbix in", Exe)
            .Add("Zorbix block out", $"  {Exe}", FirewallDirection.Out, enabled: false, allow: false);

        var result = await world.ScanAsync(await world.CaptureAsync("z"), Provider(world, firewall));

        Assert.Equal(["Zorbix block out", "Zorbix in"], Names(result));
        Assert.All(ScanWorld.All(result), finding =>
        {
            Assert.Equal(Confidence.High, finding.Confidence);
            Assert.True(finding.IsSelectable); // F-052: the removal is connected, S-11 general rules
            Assert.True(finding.IsSelectedByDefault);
            var proof = Assert.Single(finding.Evidence);
            Assert.Equal(EvidenceKind.FirewallApplication, proof.Kind);
            Assert.Equal(Exe, proof.Data[EvidenceDataKeys.Exe], ignoreCase: true);
        });
        var outbound = ScanWorld.All(result).Single(f => ((FirewallRuleTarget)f.Target).RuleId == "Zorbix block out").Evidence[0].Data;
        Assert.Equal(("Out", "Block", $"  {Exe}"), (outbound[EvidenceDataKeys.FirewallDirection], outbound[EvidenceDataKeys.FirewallAction], outbound[EvidenceDataKeys.FirewallApplication]));
        Assert.Empty(world.Anchors.System.Mutations.All);
    }

    [Fact]
    public async Task AC02_AllApplicationsEmptyPolicyUnknownOriginServiceOnlyIndirectNameRelativeOrUserVariable_NothingOffered()
    {
        using var world = NewWorld();
        var firewall = new FakeFirewall()
            .Add("all", null).Add("empty", "").Add("star", "*").Add("any", "Any")
            .Add("policy", Exe, source: FirewallRuleSource.Policy)
            .Add("unknown", Exe, source: FirewallRuleSource.Unknown)
            .Add("service", null, service: "ZorbixSvc")
            .Add("@FirewallAPI.dll,-80201", Exe)
            .Add(new FirewallRuleDefinition("package", null, Exe, null, FirewallDirection.In, true, true, 0, FirewallRuleSource.Local, HasPackage: true))
            .Add("relative", @"bin\zorbix.exe")
            .Add("appdata", @"%LOCALAPPDATA%\Zorbix\zorbix.exe")
            .Add("two-paths", @"C:\Program Files\Other\other.exe C:\Program Files\Zorbix\zorbix.exe");

        var result = await world.ScanAsync(await world.CaptureAsync("z"), Provider(world, firewall));

        Assert.Empty(ScanWorld.All(result));
    }

    [Fact]
    public async Task AC02_SameNameForDifferentExes_AnyCase_ForeignDisabledOrUnreadable_NoneOffered()
    {
        using var world = NewWorld();
        world.Anchors.Files.AddFile(@"C:\Other\other.exe");
        var firewall = new FakeFirewall()
            .Add("Update", Exe).Add("update", @"C:\Other\other.exe", enabled: false) // same name without case, another exe
            .Add("Own", Exe).AddUnreadable("OWN") // a duplicate that cannot be read still counts
            .Add("Own-policy", Exe).Add("own-policy", Exe, source: FirewallRuleSource.Policy)
            .Add("Unique", Exe);

        var result = await world.ScanAsync(await world.CaptureAsync("z"), Provider(world, firewall));

        Assert.Equal(["Unique"], Names(result));
    }

    [Fact]
    public async Task P105_SeveralRulesOfOneName_OneFindingWithTheWholeSet_OnlyWhenEveryOnePasses()
    {
        using var world = NewWorld();
        world.Anchors.Files.AddFile(Root + @"\helper.exe").AddFile(@"C:\Other\other.exe");
        var firewall = new FakeFirewall()
            .Add("Frost", Exe).Add("Frost", Exe).Add("Frost", Root + @"\helper.exe", FirewallDirection.Out) // TCP, UDP, another own file
            .Add("Mixed", Exe).Add("Mixed", @"C:\Other\other.exe")
            .Add("Cased", Exe).Add("CASED", Exe);
        for (var i = 0; i <= FirewallRuleDetailsRead.MaxRulesPerName; i++)
        {
            firewall.Add("Flood", Exe);
        }

        var targets = await world.CaptureAsync("z");
        var result = await world.ScanAsync(targets, Provider(world, firewall));

        var finding = Assert.Single(ScanWorld.All(result));
        Assert.Equal("Frost", ((FirewallRuleTarget)finding.Target).RuleId);
        Assert.Equal("3", Assert.Single(finding.Evidence).Data[EvidenceDataKeys.FirewallRuleCount]);

        async Task<bool> Check() => await Reconfirm.RunAsync(firewall, world.Anchors.System.FileSystem, world.Anchors.System.Environment,
            world.Anchors.Normalizer, await world.Anchors.IndexAsync(targets), finding, new ListLogger<FirewallLeftoverProvider>(), CancellationToken.None);

        Assert.True(await Check());
        firewall.Add("Frost", Exe);
        Assert.False(await Check()); // one rule more than was found
        firewall.Remove("Frost").Add("Frost", Exe);
        Assert.False(await Check()); // fewer
    }

    [Fact]
    public async Task R14_NamesDifferingOnlyBySpaces_AreOneAddress_ServiceWithOwnPathAndSystemVariableAreOffered()
    {
        using var world = NewWorld();
        var firewall = new FakeFirewall()
            .Add("Dup", Exe).Add("Dup ", Exe) // a trailing space: the same address for the system
            .Add("Spaced ", Exe) // never offered: the name is not trimmed
            .Add("Svc", Exe, service: "ZorbixSvc")
            .Add("Var", @"%ProgramFiles%\Zorbix\zorbix.exe");

        var result = await world.ScanAsync(await world.CaptureAsync("z"), Provider(world, firewall));

        Assert.Equal(["Svc", "Var"], Names(result));
    }

    [Fact]
    public async Task R15_Check_MissingOrForeignEvidence_MissingSafetyData()
    {
        using var world = NewWorld();
        var firewall = new FakeFirewall().Add("zorbix", Exe);
        var targets = await world.CaptureAsync("z");
        var finding = Assert.Single(ScanWorld.All(await world.ScanAsync(targets, Provider(world, firewall))));
        var checks = new ServiceChecks(await world.Anchors.IndexAsync(targets), new OwnershipResolver(await world.Anchors.IndexAsync(targets), []), _ => false);
        var bare = Finding.Create(new Candidate(finding.Target, FindingGroup.Firewall, [new Evidence(EvidenceKind.PathInsideInstallRoot, Confidence.High, finding.Owner.Program, "x", [new(EvidenceDataKeys.Root, Root)], coversContents: true)]), finding.Owner, targets);

        Assert.Equal("MissingSafetyData", FirewallLocations.Check(bare, await firewall.GetRulesAsync(CancellationToken.None), checks,
            world.Anchors.System.FileSystem, world.Anchors.System.Environment, world.Anchors.Normalizer, new ListLogger<FirewallLeftoverProvider>()));
    }

    [Fact]
    public async Task AC02_RuleWithUnreadableName_UniquenessCannotBeProved_NothingOffered()
    {
        using var world = NewWorld();
        var firewall = new FakeFirewall().Add("Zorbix", Exe).AddUnreadable("");

        Assert.Empty(ScanWorld.All(await world.ScanAsync(await world.CaptureAsync("z"), Provider(world, firewall))));
    }

    [Fact]
    public async Task AC03_Viewer2UnknownVariableLinkWindowsAndNeighbour_NoRule_InsideRootFoundByRoot_MissingFileStillFound()
    {
        using var world = NewWorld("v", "Viewer", @"C:\Program Files\Viewer", @"C:\Program Files\Viewer\viewer.exe");
        world.Anchors.Files.AddFile(@"C:\Program Files\Viewer2\v2.exe").AddFile(@"C:\Windows\notepad.exe").AddFile(@"C:\Elsewhere\x.exe")
            .AddJunction(@"C:\Program Files\Viewer\lnk", @"C:\Elsewhere");
        var firewall = new FakeFirewall()
            .Add("own", @"C:\Program Files\Viewer\bin\v.exe") // the file is gone after the uninstall, the binding is provable
            .Add("neighbour", @"C:\Program Files\Viewer2\v2.exe")
            .Add("unknown", @"%UNKNOWN%\v.exe")
            .Add("link", @"C:\Program Files\Viewer\lnk\x.exe")
            .Add("windows", @"C:\Windows\notepad.exe");

        var result = await world.ScanAsync(await world.CaptureAsync("v"), Provider(world, firewall));

        Assert.Equal(["own"], Names(result));
        Assert.Empty(Names(result, FindingGroup.Skipped));
        Assert.Equal(@"C:\Program Files\Viewer", Assert.Single(ScanWorld.All(result)).Evidence[0].Data[EvidenceDataKeys.Root], ignoreCase: true);
    }

    [Fact]
    public async Task AC03_NestedForeignInstallNotOffered_F082ConflictShownAsSkipped()
    {
        using var nested = NewWorld("v", "Viewer", @"C:\Program Files\Viewer", @"C:\Program Files\Viewer\viewer.exe");
        nested.Anchors.Files.AddFile(@"C:\Program Files\Viewer\plugins\inner\inner.exe");
        nested.Anchors.Add("inner", "Inner Tool", @"C:\Program Files\Viewer\plugins\inner", icon: @"C:\Program Files\Viewer\plugins\inner\inner.exe");
        var inner = new FakeFirewall().Add("inner", @"C:\Program Files\Viewer\plugins\inner\inner.exe");

        Assert.Empty(ScanWorld.All(await nested.ScanAsync(await nested.CaptureAsync("v"), Provider(nested, inner))));

        using var shared = NewWorld("v", "Viewer", @"C:\Program Files\Viewer", @"C:\Program Files\Viewer\viewer.exe");
        shared.Anchors.Add("bundle", "Bundle", @"C:\Program Files\Viewer", icon: @"C:\Program Files\Viewer\viewer.exe");
        var conflict = new FakeFirewall().Add("viewer", @"C:\Program Files\Viewer\viewer.exe");

        var result = await shared.ScanAsync(await shared.CaptureAsync("v"), Provider(shared, conflict));

        Assert.Empty(Names(result));
        var skipped = Assert.Single(ScanWorld.All(result));
        Assert.Equal(FindingGroup.Skipped, skipped.Group);
        Assert.Equal("bundle", Assert.Single(skipped.SkipReason!.Programs).Id.Value);
        Assert.False(skipped.IsSelectable);
    }

    [Fact]
    public async Task AC03_UnknownWindowsFolder_NothingOffered()
    {
        using var world = NewWorld();
        world.Anchors.System.Environment.SetKnownFolder(KnownFolder.Windows, null);

        Assert.Empty(ScanWorld.All(await world.ScanAsync(await world.CaptureAsync("z"), Provider(world, new FakeFirewall().Add("r", Exe)))));
    }

    [Fact]
    public async Task AC04_UnreadableRuleBeforeOwn_OwnFound_SecondSearchCancelledFastWithoutChanges()
    {
        using var world = NewWorld();
        var firewall = new FakeFirewall().AddUnreadable("a-locked").Add("zorbix", Exe);
        var provider = Provider(world, firewall);
        var targets = await world.CaptureAsync("z");

        var result = await world.ScanAsync(targets, provider);

        Assert.Equal(["zorbix"], Names(result));
        Assert.Empty(world.Anchors.System.Mutations.All);

        firewall.Hold();
        using var cts = new CancellationTokenSource();
        var context = new ScanContext(targets, targets.All, await world.Anchors.IndexAsync(targets), world.Anchors.Snapshot(), world.Anchors.Settings.Current);
        var task = provider.ScanAsync(context, cts.Token);
        var watch = Stopwatch.StartNew();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.True(watch.ElapsedMilliseconds <= 1000, $"{watch.ElapsedMilliseconds} ms");
        Assert.Empty(world.Anchors.System.Mutations.All);
    }

    [Fact]
    public async Task AC04_ListFailure_GoesToTheScannerAsSourceFailure()
    {
        using var world = NewWorld();
        var firewall = new FakeFirewall { ListFailure = new SystemIoException(IoErrorKind.AccessDenied, "firewall") };
        var targets = await world.CaptureAsync("z");
        var context = new ScanContext(targets, targets.All, await world.Anchors.IndexAsync(targets), world.Anchors.Snapshot(), world.Anchors.Settings.Current);

        await Assert.ThrowsAsync<SystemIoException>(() => Provider(world, firewall).ScanAsync(context, CancellationToken.None));
    }

    [Fact]
    public async Task AC05_Reconfirm_RedirectedChangedDuplicatedPolicyGoneOrClosed_OwnershipNotConfirmed()
    {
        using var world = NewWorld();
        world.Anchors.Files.AddFile(@"C:\Other\other.exe");
        var firewall = new FakeFirewall().Add("zorbix", Exe).Add("neighbour", Exe);
        var targets = await world.CaptureAsync("z");
        var index = await world.Anchors.IndexAsync(targets);
        var finding = Assert.Single(ScanWorld.All(await world.ScanAsync(targets, Provider(world, firewall))), f => ((FirewallRuleTarget)f.Target).RuleId == "zorbix");
        var log = new ListLogger<FirewallLeftoverProvider>();

        Task<bool> Check() => Reconfirm.RunAsync(firewall, world.Anchors.System.FileSystem, world.Anchors.System.Environment, world.Anchors.Normalizer, index, finding, log, CancellationToken.None);

        Assert.True(await Check());
        firewall.Remove("zorbix").Add("zorbix", @"C:\Other\other.exe");
        Assert.False(await Check()); // redirected to another program
        firewall.Remove("zorbix").Add("zorbix", Exe, FirewallDirection.Out);
        Assert.False(await Check()); // another direction
        firewall.Remove("zorbix").Add("zorbix", Exe, allow: false);
        Assert.False(await Check()); // another action
        firewall.Remove("zorbix").Add("zorbix", Exe, source: FirewallRuleSource.Policy);
        Assert.False(await Check()); // now managed by a policy
        firewall.Remove("zorbix").Add("zorbix", Exe).Add("Zorbix", @"C:\Other\other.exe");
        Assert.False(await Check()); // a namesake appeared: the name no longer addresses one rule
        firewall.Remove("Zorbix").Remove("zorbix").Add("zorbix", Exe);
        Assert.True(await Check());
        firewall.Remove("zorbix");
        Assert.False(await Check()); // gone

        firewall.Add("zorbix", Exe).AddUnreadable("other-locked");
        Assert.True(await Check()); // an unreadable foreign entry with a known name does not hide anything
        firewall.AddUnreadable("");
        Assert.False(await Check()); // an entry with an unreadable name: uniqueness cannot be proved
        firewall.ListFailure = new SystemIoException(IoErrorKind.AccessDenied, "firewall");
        Assert.False(await Check()); // the pass fails
    }

    [Fact]
    public async Task AC05_Reconfirm_NewNestedInstallJunctionOrUnknownWindows_OwnershipNotConfirmed()
    {
        using var world = NewWorld();
        world.Anchors.Files.AddFile(Root + @"\bin\a.exe").AddFile(@"C:\Elsewhere\a.exe");
        var firewall = new FakeFirewall().Add("zorbix", Root + @"\bin\a.exe");
        var targets = await world.CaptureAsync("z");
        var finding = Assert.Single(ScanWorld.All(await world.ScanAsync(targets, Provider(world, firewall))));
        var log = new ListLogger<FirewallLeftoverProvider>();

        async Task<bool> Check() => await Reconfirm.RunAsync(firewall, world.Anchors.System.FileSystem, world.Anchors.System.Environment,
            world.Anchors.Normalizer, await world.Anchors.IndexAsync(targets), finding, log, CancellationToken.None);

        Assert.True(await Check());
        world.Anchors.System.Environment.SetKnownFolder(KnownFolder.Windows, null);
        Assert.False(await Check()); // S-03 cannot be judged
        world.Anchors.System.Environment.SetKnownFolder(KnownFolder.Windows, @"C:\Windows");
        world.Anchors.Files.ReplaceWithJunction(Root + @"\bin", @"C:\Elsewhere");
        Assert.False(await Check()); // S-13
    }

    [Fact]
    public async Task AC05_Reconfirm_AnotherProgramNowClaimsTheFolder_OwnershipNotConfirmed()
    {
        using var world = NewWorld();
        world.Anchors.Files.AddFile(Root + @"\bin\a.exe");
        var firewall = new FakeFirewall().Add("zorbix", Root + @"\bin\a.exe");
        var targets = await world.CaptureAsync("z");
        var finding = Assert.Single(ScanWorld.All(await world.ScanAsync(targets, Provider(world, firewall))));
        world.Anchors.Add("inner", "Inner Tool", Root + @"\bin", icon: Root + @"\bin\a.exe");

        Assert.False(await Reconfirm.RunAsync(firewall, world.Anchors.System.FileSystem, world.Anchors.System.Environment,
            world.Anchors.Normalizer, await world.Anchors.IndexAsync(targets), finding, new ListLogger<FirewallLeftoverProvider>(), CancellationToken.None)); // S-05/S-06
    }
}
