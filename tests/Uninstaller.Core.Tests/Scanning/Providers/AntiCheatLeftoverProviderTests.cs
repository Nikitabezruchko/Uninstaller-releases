using System.Collections.Immutable;
using System.Diagnostics;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Scanning.Providers;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Scanning.Providers;

/// <summary>F-070 through the contributor (before the uninstall), the index and the scanner with the real guard, on fakes (S-17).</summary>
public sealed class AntiCheatLeftoverProviderTests
{
    private const string Eac = @"C:\Program Files (x86)\EasyAntiCheat";
    private const string BattlEyeFolder = @"C:\Program Files (x86)\Common Files\BattlEye";
    private const string EacCommand = $@"""{Eac}\EasyAntiCheat.exe"" -service";

    private sealed class Rig : IDisposable
    {
        public Rig()
        {
            World.Anchors.Contributors.Add(new AntiCheatAnchorContributor(World.Anchors.Files, World.Anchors.Normalizer, new ListLogger<AntiCheatAnchorContributor>()));
            World.Anchors.Files.AddDirectory(Eac).AddFile($@"{Eac}\EasyAntiCheat.exe");
            Services.Add("EasyAntiCheat", ServiceKind.OwnProcess, EacCommand);
        }

        public ScanWorld World { get; } = new();

        public FakeServiceManager Services { get; } = new();

        public AntiCheatLeftoverProvider Provider => new(
            Services, World.Anchors.System.Environment, World.Anchors.Files, World.Anchors.Normalizer, new ListLogger<AntiCheatLeftoverProvider>());

        public void Game(string id, string name, string? root = null, string marker = @"EasyAntiCheat\EasyAntiCheat_Setup.exe", ProgramTraits traits = ProgramTraits.Game)
        {
            root ??= $@"C:\Program Files\{name}";
            World.Anchors.Add(id, name, location: root, traits: traits);
            World.Anchors.Files.AddDirectory(root);
            if (marker.Length > 0)
            {
                World.Anchors.Files.AddFile($@"{root}\{marker}");
            }
        }

        public async Task<(ScanRequest Request, RemovalTargets Targets)> UninstallAsync(string primary, string[]? additional = null, SourceState state = SourceState.Loaded, bool noSources = false)
        {
            additional ??= [];
            var targets = await World.CaptureAsync(primary, additional); // anchors are taken BEFORE the uninstall
            World.Anchors.Remove(primary);
            foreach (var other in additional)
            {
                World.Anchors.Remove(other);
            }

            var request = await World.RequestAsync(targets);
            var sources = noSources ? ImmutableDictionary<string, SourceStatus>.Empty : ImmutableDictionary<string, SourceStatus>.Empty.Add("registry", new SourceStatus(state, null));
            return (request with { Catalog = request.Catalog with { Sources = sources } }, targets);
        }

        public async Task<ScanResult> ScanAsync(string primary, string[]? additional = null, SourceState state = SourceState.Loaded, bool noSources = false)
        {
            var (request, _) = await UninstallAsync(primary, additional, state, noSources);
            return await World.Scanner(Provider).ScanAsync(request, null, TestContext.Current.CancellationToken);
        }

        public void Dispose() => World.Dispose();
    }

    private static Finding[] Found(ScanResult result) => [.. ScanWorld.All(result)];

    private static Finding Folder(ScanResult result, string path) =>
        Found(result).Single(f => string.Equals(ScanWorld.Text(f.Target), path, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public async Task S06_AC01_AC09_OnlyTheTargetUsedTheAntiCheat_FolderAndServiceMediumSelected()
    {
        using var rig = new Rig();
        rig.Game("g", "Game X");

        var result = await rig.ScanAsync("g");

        var folder = Folder(result, Eac);
        var service = Found(result).Single(f => f.Target is ServiceTarget { ServiceName: "EasyAntiCheat" });
        Assert.All((Finding[])[folder, service], f =>
        {
            Assert.Equal(Confidence.Medium, f.Confidence);
            Assert.True(f.IsSelectable);
            Assert.True(f.IsSelectedByDefault);
            Assert.Equal("g", f.Owner.Program.Value);
            Assert.Null(f.SkipReason);
            Assert.Contains(f.Evidence, e => e.Kind == EvidenceKind.AntiCheatShared && e.Data[EvidenceDataKeys.AntiCheat] == "eac");
        });
        Assert.Equal(FindingGroup.Files, folder.Group);
        Assert.Equal(FindingGroup.Services, service.Group);
        Assert.Equal(2, Found(result).Length);
    }

    [Fact]
    public async Task S05_AC02_AnotherInstalledGameUsesTheSameAntiCheat_OnlyASkippedRow()
    {
        using var rig = new Rig();
        rig.Game("g", "Game X");
        rig.Game("y", "Game Y");

        var result = await rig.ScanAsync("g");

        var skipped = Assert.Single(Found(result));
        Assert.Equal(FindingGroup.Skipped, skipped.Group);
        Assert.False(skipped.IsSelectable);
        Assert.Equal(SkipReasonKind.AntiCheatInUse, skipped.SkipReason!.Kind);
        Assert.Equal("Game Y", skipped.SkipReason.Data[EvidenceDataKeys.Program]);
        Assert.Equal(Eac, ScanWorld.Text(skipped.Target), ignoreCase: true);
    }

    [Fact]
    public async Task AC02_AnotherProviderProposesAFileInsideASkippedFolder_ScanCompletesAndTheFileInheritsTheSkip()
    {
        using var rig = new Rig();
        rig.Game("g", "Game X");
        rig.Game("y", "Game Y");
        rig.World.Anchors.Files.AddFile($@"{Eac}\data.bin");
        var (request, _) = await rig.UninstallAsync("g");
        var other = new TestProvider("other", rig.World.File($@"{Eac}\data.bin", "g"));

        var result = await rig.World.Scanner(rig.Provider, other).ScanAsync(request, null, TestContext.Current.CancellationToken);

        Assert.Equal(ScanStatus.Completed, result.Status);
        var file = Found(result).Single(f => ScanWorld.Text(f.Target).EndsWith("data.bin", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(SkipReasonKind.AntiCheatInUse, file.SkipReason!.Kind);
        Assert.False(file.IsSelectable);
    }

    [Fact]
    public async Task AC02_ForeignProgramOfAnotherTypeWithTheMarker_AlsoBlocks()
    {
        using var rig = new Rig();
        rig.Game("g", "Game X");
        rig.Game("t", "Mod Tool", traits: ProgramTraits.None);

        var result = await rig.ScanAsync("g");

        Assert.Equal(SkipReasonKind.AntiCheatInUse, Assert.Single(Found(result)).SkipReason!.Kind);
    }

    [Fact]
    public async Task AC02_InstalledAntiCheatProgramOfTheSameFamily_Blocks()
    {
        using var rig = new Rig();
        rig.Game("g", "Game X");
        rig.World.Anchors.Add("e", "Easy Anti-Cheat", location: @"C:\Program Files (x86)\Easy Anti-Cheat", traits: ProgramTraits.AntiCheat);

        var result = await rig.ScanAsync("g");

        // Its name also matches the folder, so the S-06 conflict (which takes precedence) names it; either way the row is only shown.
        var skipped = Assert.Single(Found(result));
        Assert.Equal(FindingGroup.Skipped, skipped.Group);
        Assert.False(skipped.IsSelectable);
        Assert.Contains("Easy Anti-Cheat", skipped.SkipReason!.Programs.Select(p => p.DisplayName).Concat(skipped.SkipReason.Data.Values));
        Assert.Empty(rig.Services.Calls);
    }

    [Theory]
    [InlineData(SourceState.Failed)]
    [InlineData(SourceState.Partial)]
    [InlineData(SourceState.Loading)]
    public async Task AC03_ASourceOfTheCatalogIsNotLoaded_NothingProposedAndTheReasonIsShown(SourceState state)
    {
        using var rig = new Rig();
        rig.Game("g", "Game X");

        var result = await rig.ScanAsync("g", state: state);

        var skipped = Assert.Single(Found(result));
        Assert.Equal(SkipReasonKind.AntiCheatCatalogIncomplete, skipped.SkipReason!.Kind);
        Assert.False(skipped.IsSelectable);
        Assert.Empty(rig.Services.Calls);
    }

    [Fact]
    public async Task AC03_NoSourcesAtAll_IsNotVerifiable()
    {
        using var rig = new Rig();
        rig.Game("g", "Game X");

        var result = await rig.ScanAsync("g", noSources: true);

        Assert.Equal(SkipReasonKind.AntiCheatCatalogIncomplete, Assert.Single(Found(result)).SkipReason!.Kind);
    }

    [Theory]
    [InlineData(@"E:\Games\Game Z")] // a disconnected drive
    [InlineData("")] // the root is unknown
    public async Task AC03_ARemainingGameCannotBeChecked_NothingProposed(string root)
    {
        using var rig = new Rig();
        rig.Game("g", "Game X");
        rig.World.Anchors.Add("z", "Game Z", location: root.Length == 0 ? null : root, traits: ProgramTraits.Game);

        var result = await rig.ScanAsync("g");

        var skipped = Assert.Single(Found(result));
        Assert.Equal(SkipReasonKind.AntiCheatCannotVerify, skipped.SkipReason!.Kind);
        Assert.Equal("Game Z", skipped.SkipReason.Data[EvidenceDataKeys.Program]);
        Assert.False(skipped.IsSelectable);
    }

    [Fact]
    public async Task AC04_TargetWithoutAMarker_NothingIsFoundAndNothingIsRead()
    {
        using var rig = new Rig();
        rig.Game("g", "Game X", marker: "");
        var targets = await rig.World.CaptureAsync("g");
        rig.World.Anchors.Remove("g");
        var reads = new List<string>();
        rig.World.Anchors.Files.OnOperation = (op, path) =>
        {
            lock (reads)
            {
                reads.Add(path);
            }
        };

        var result = await rig.World.ScanAsync(targets, rig.Provider);

        Assert.Empty(result.Findings);
        Assert.Empty(rig.Services.Calls);
        Assert.DoesNotContain(reads, p => p.StartsWith(Eac, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AC04_TargetThatIsNotAGame_NoAnchor()
    {
        using var rig = new Rig();
        rig.Game("g", "Tool X", traits: ProgramTraits.None);

        var targets = await rig.World.CaptureAsync("g");

        Assert.DoesNotContain(targets.Primary.Anchors.Extra, a => a.Kind == AntiCheatMarkers.AnchorKind);
    }

    [Fact]
    public async Task FR2_RootNotClearlyTheTargets_NoAnchor()
    {
        using var rig = new Rig();
        rig.Game("g", "Game X", root: @"D:\Games");

        var targets = await rig.World.CaptureAsync("g");

        Assert.DoesNotContain(targets.Primary.Anchors.Extra, a => a.Kind == AntiCheatMarkers.AnchorKind);
    }

    [Fact]
    public async Task AC05_ServiceImageOutsideTheFolder_NotAFinding_FolderStillIs()
    {
        using var rig = new Rig();
        rig.Game("g", "Game X");
        rig.World.Anchors.Files.AddFile(@"C:\Tools\evil.exe");
        rig.Services.Add("EasyAntiCheat", ServiceKind.OwnProcess, @"C:\Tools\evil.exe");

        var result = await rig.ScanAsync("g");

        Assert.Equal(Eac, ScanWorld.Text(Assert.Single(Found(result)).Target), ignoreCase: true);
    }

    [Fact]
    public async Task AC05_AC07_BattlEye_FolderAndServiceFound_DriverOnlyAShownRow_CommonFilesNever()
    {
        using var rig = new Rig();
        rig.Game("g", "Game X", marker: @"BattlEye\BEService_x64.exe");
        rig.World.Anchors.Files.AddDirectory(BattlEyeFolder).AddFile($@"{BattlEyeFolder}\BEService.exe").AddFile($@"{BattlEyeFolder}\BEDaisy.sys");
        rig.Services.Add("BEService", ServiceKind.OwnProcess, $@"""{BattlEyeFolder}\BEService.exe""")
            .Add("BEDaisy", ServiceKind.Driver, $@"\??\{BattlEyeFolder}\BEDaisy.sys");

        var result = await rig.ScanAsync("g");

        Assert.Contains(Found(result), f => f.Target is ServiceTarget { ServiceName: "BEService" } && f.IsSelectedByDefault);
        var driver = Found(result).Single(f => f.Target is ServiceTarget { ServiceName: "BEDaisy" });
        Assert.Equal(FindingGroup.Skipped, driver.Group);
        Assert.Equal(SkipReasonKind.AntiCheatDriver, driver.SkipReason!.Kind);
        Assert.False(driver.IsSelectable);
        Assert.False(driver.IsSelectedByDefault);
        Assert.True(Folder(result, BattlEyeFolder).IsSelectedByDefault);
        Assert.DoesNotContain(Found(result), f => string.Equals(ScanWorld.Text(f.Target), @"C:\Program Files (x86)\Common Files", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(Found(result), f => f.Target is ServiceTarget { ServiceName: "EasyAntiCheat" });
    }

    [Fact]
    public async Task AC05_DriverOutsideTheExpectedPlace_IsNotShownAtAll()
    {
        using var rig = new Rig();
        rig.Game("g", "Game X", marker: @"BattlEye\BEService_x64.exe");
        rig.World.Anchors.Files.AddDirectory(BattlEyeFolder).AddFile(@"C:\Windows\System32\drivers\BEDaisy.sys");
        rig.Services.Add("BEDaisy", ServiceKind.Driver, @"\??\C:\Windows\System32\drivers\BEDaisy.sys");

        var result = await rig.ScanAsync("g");

        Assert.DoesNotContain(Found(result), f => f.Target is ServiceTarget);
    }

    [Fact]
    public async Task AC06_RiotVanguard_NeverAFindingNorASkippedRow()
    {
        using var rig = new Rig();
        rig.Game("g", "Riot Game", marker: "");
        rig.World.Anchors.Files.AddDirectory(@"C:\Program Files\Riot Vanguard").AddFile(@"C:\Program Files\Riot Vanguard\vgc.exe");
        rig.Services.Add("vgk", ServiceKind.Driver, @"\??\C:\Windows\System32\drivers\vgk.sys").Add("vgc", ServiceKind.OwnProcess, @"""C:\Program Files\Riot Vanguard\vgc.exe""");

        var result = await rig.ScanAsync("g");

        Assert.DoesNotContain(Found(result), f => f.Target is ServiceTarget || ScanWorld.Text(f.Target).Contains("Vanguard", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AC07_SharedFolderIsAJunctionToWindows_LinkItselfNothingEntered_NoService()
    {
        using var rig = new Rig();
        rig.Game("g", "Game X");
        rig.World.Anchors.Files.AddFile(@"C:\Windows\System32\kernel32.dll");
        rig.World.Anchors.Files.ReplaceWithJunction(Eac, @"C:\Windows");
        var listed = new List<string>();
        rig.World.Anchors.Files.OnOperation = (op, path) =>
        {
            if (op == FakeFileSystemOperation.EnumerateDirectory)
            {
                lock (listed)
                {
                    listed.Add(path);
                }
            }
        };

        var result = await rig.ScanAsync("g");

        var link = Assert.Single(Found(result));
        Assert.Equal(Eac, ScanWorld.Text(link.Target), ignoreCase: true);
        Assert.Equal(0, link.SizeBytes);
        Assert.DoesNotContain(listed, p => p.StartsWith(@"C:\Windows", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AC08_ProgramInstalledInsideTheSharedFolder_FolderIsNotRemovedAsAWhole()
    {
        using var rig = new Rig();
        rig.Game("g", "Game X");
        rig.World.Anchors.Add("tool", "Side Tool", location: $@"{Eac}\Tool");
        rig.World.Anchors.Files.AddDirectory($@"{Eac}\Tool").AddFile($@"{Eac}\Tool\tool.exe");

        var result = await rig.ScanAsync("g");

        var folder = Folder(result, Eac);
        Assert.Contains(folder.Contents!.Excluded, e => e.Reason == ExclusionReason.ProgramRoot && string.Equals(ScanWorld.Text(e.Target), $@"{Eac}\Tool", StringComparison.OrdinalIgnoreCase));
        Assert.NotEqual(ContentMode.Whole, folder.Contents.Mode);
        Assert.DoesNotContain(Found(result), f => f.IsSelectedByDefault && ScanWorld.Text(f.Target).StartsWith($@"{Eac}\Tool", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task S1_1_RemainingProgramWalkRunsOutOfBudgetBeforeTheMarkerFolder_StillInUse(bool isGame)
    {
        using var rig = new Rig();
        rig.Game("g", "Game X");
        rig.Game("q", "Game Q", traits: isGame ? ProgramTraits.Game : ProgramTraits.None);
        rig.World.Anchors.Files.AddDirectory(@"C:\Program Files\Game Q\Content");
        for (var i = 0; i < AntiCheatMarkers.MaxEntries + 500; i++)
        {
            rig.World.Anchors.Files.AddFile($@"C:\Program Files\Game Q\Content\f{i}.bin");
        }

        var result = await rig.ScanAsync("g");

        var skipped = Assert.Single(Found(result));
        Assert.Equal(SkipReasonKind.AntiCheatInUse, skipped.SkipReason!.Kind);
        Assert.False(skipped.IsSelectable);
        Assert.DoesNotContain(Found(result), f => f.Target is ServiceTarget);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task S1_1_MarkerFolderOfARemainingProgramIsAJunction_CannotVerify(bool isGame)
    {
        using var rig = new Rig();
        rig.Game("g", "Game X");
        rig.Game("q", "Game Q", marker: "", traits: isGame ? ProgramTraits.Game : ProgramTraits.None);
        rig.World.Anchors.Files.AddDirectory(@"C:\Elsewhere").AddFile(@"C:\Elsewhere\EasyAntiCheat_Setup.exe")
            .AddJunction(@"C:\Program Files\Game Q\EasyAntiCheat", @"C:\Elsewhere");

        var result = await rig.ScanAsync("g");

        var skipped = Assert.Single(Found(result));
        Assert.Equal(SkipReasonKind.AntiCheatCannotVerify, skipped.SkipReason!.Kind);
        Assert.Equal("Game Q", skipped.SkipReason.Data[EvidenceDataKeys.Program]);
        Assert.False(skipped.IsSelectable);
    }

    [Fact]
    public async Task R1_2_SharedFolderIsTheRootOfAnInstalledProgram_NeverSelectable()
    {
        using var rig = new Rig();
        rig.Game("g", "Game X");
        rig.World.Anchors.Add("e", "Easy Anti-Cheat Service", location: Eac, traits: ProgramTraits.AntiCheat);

        var result = await rig.ScanAsync("g");

        Assert.All(Found(result), f => Assert.False(f.IsSelectedByDefault));
        Assert.DoesNotContain(Found(result), f => f.Target is ServiceTarget);
    }

    [Fact]
    public async Task R1_3_RemovalCheck_OtherBranchesRefuse()
    {
        using var rig = new Rig();
        rig.Game("g", "Game X");
        var (request, targets) = await rig.UninstallAsync("g");
        var scan = await rig.World.Scanner(rig.Provider).ScanAsync(request, null, TestContext.Current.CancellationToken);
        var service = Found(scan).Single(f => f.Target is ServiceTarget);
        var system = rig.World.Anchors.System;
        var normalizer = rig.World.Anchors.Normalizer;

        string? Check(Finding finding, ForeignInstallIndex index, string? command = EacCommand) => ServiceLocations.Check(
            finding, ServiceKind.OwnProcess, command, new ServiceChecks(index, new OwnershipResolver(index, []), _ => false), system.FileSystem, system.Environment,
            normalizer, new ListLogger<ServiceRemovalChecks>());

        Finding WithData(string name, params (string Key, string Value)[] data) => Finding.Create(
            new Candidate(new ServiceTarget(name), FindingGroup.Services,
                [new Evidence(EvidenceKind.AntiCheatShared, Confidence.Medium, targets.Primary.Program, "x", data.Select(d => new KeyValuePair<string, string>(d.Key, d.Value)))]),
            targets.Primary, targets);

        // MissingSafetyData: no command in the evidence; unknown anti-cheat id.
        Assert.Equal("MissingSafetyData", Check(WithData("EasyAntiCheat", (EvidenceDataKeys.AntiCheat, "eac"), (EvidenceDataKeys.Root, Eac)), request.Index!));
        Assert.Equal("MissingSafetyData", Check(WithData("EasyAntiCheat", (EvidenceDataKeys.AntiCheat, "nope"), (EvidenceDataKeys.Root, Eac), (EvidenceDataKeys.ServiceCommand, EacCommand)), request.Index!));

        // A root or a service name that is not in the catalog.
        Assert.Equal("ObjectChanged", Check(WithData("EasyAntiCheat", (EvidenceDataKeys.AntiCheat, "eac"), (EvidenceDataKeys.Root, @"C:\Tools"), (EvidenceDataKeys.ServiceCommand, EacCommand)), request.Index!));
        Assert.Equal("ObjectChanged", Check(WithData("Other", (EvidenceDataKeys.AntiCheat, "eac"), (EvidenceDataKeys.Root, Eac), (EvidenceDataKeys.ServiceCommand, EacCommand)), request.Index!));

        // S-05: a program installed into the folder between the search and the removal.
        rig.World.Anchors.Add("late", "Late Tool", location: Eac);
        var lateIndex = await rig.World.Anchors.IndexAsync(targets);
        Assert.Equal("S-05", Check(service, lateIndex));

        // S-13: the folder became a link.
        rig.World.Anchors.Files.ReplaceWithJunction(Eac, @"C:\Windows");
        Assert.Equal("S-13", Check(service, request.Index!));
    }

    [Fact]
    public async Task R1_3_RemovalCheck_FolderOfTheCatalogInsideWindows_S03()
    {
        using var rig = new Rig();
        rig.Game("g", "Game X");
        var (request, targets) = await rig.UninstallAsync("g");
        var scan = await rig.World.Scanner(rig.Provider).ScanAsync(request, null, TestContext.Current.CancellationToken);
        var service = Found(scan).Single(f => f.Target is ServiceTarget);
        var system = rig.World.Anchors.System;
        system.Environment.SetKnownFolder(KnownFolder.Windows, @"C:\Program Files (x86)");

        var code = ServiceLocations.Check(service, ServiceKind.OwnProcess, EacCommand, new ServiceChecks(request.Index!, new OwnershipResolver(request.Index!, []), _ => false),
            system.FileSystem, system.Environment, rig.World.Anchors.Normalizer, new ListLogger<ServiceRemovalChecks>());

        Assert.Equal("S-03", code);
        Assert.NotNull(targets);
    }

    [Fact]
    public async Task AC09_TargetChosenWithALauncher_OwnerIsTheGame_NotTicked()
    {
        using var rig = new Rig();
        rig.Game("l", "Some Launcher", marker: "", traits: ProgramTraits.Launcher);
        rig.Game("g", "Game X");

        var result = await rig.ScanAsync("l", ["g"]);

        Assert.NotEmpty(Found(result));
        Assert.All(Found(result), f =>
        {
            Assert.Equal("g", f.Owner.Program.Value);
            Assert.False(f.IsSelectedByDefault);
        });
    }

    [Fact]
    public async Task AC10_ReadOnly_OnlyTheCatalogPathsAndTheRoots_CancelledTokenStops()
    {
        using var rig = new Rig();
        rig.Game("g", "Game X");
        rig.Game("o", "Other Game", marker: "");
        rig.World.Anchors.Files.AddDirectory(@"C:\Program Files (x86)\Unrelated").AddFile(@"C:\Program Files (x86)\Unrelated\a.exe");
        var (request, targets) = await rig.UninstallAsync("g");
        var visited = new List<string>();
        rig.World.Anchors.Files.OnOperation = (op, path) =>
        {
            if (op is FakeFileSystemOperation.GetEntry or FakeFileSystemOperation.EnumerateDirectory)
            {
                lock (visited)
                {
                    visited.Add(path);
                }
            }
        };
        var context = new ScanContext(targets, targets.All, request.Index, request.Catalog, rig.World.Anchors.Settings.Current);

        var found = await rig.Provider.ScanAsync(context, TestContext.Current.CancellationToken);

        Assert.NotEmpty(found);
        Assert.DoesNotContain(visited, p => p.Contains("Unrelated", StringComparison.OrdinalIgnoreCase));
        Assert.True(rig.World.Anchors.System.Mutations.IsEmpty);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Provider.ScanAsync(context, cts.Token));
    }

    [Fact]
    public async Task AC10_ThousandProgramsInTheCatalog_UnderASecond()
    {
        using var rig = new Rig();
        rig.Game("g", "Game X");
        for (var i = 0; i < 1000; i++)
        {
            rig.Game($"p{i}", $"Program {i}", marker: "bin\\a.dll", traits: i % 2 == 0 ? ProgramTraits.Game : ProgramTraits.None);
        }

        var (request, targets) = await rig.UninstallAsync("g");
        var context = new ScanContext(targets, targets.All, request.Index, request.Catalog, rig.World.Anchors.Settings.Current);
        var clock = Stopwatch.StartNew();

        var found = await rig.Provider.ScanAsync(context, TestContext.Current.CancellationToken);

        clock.Stop();
        Assert.True(clock.ElapsedMilliseconds <= 1000, $"took {clock.ElapsedMilliseconds} ms");
        Assert.NotEmpty(found);
        Assert.All(found, c => Assert.Null(c.Skip?.Kind is SkipReasonKind.PossiblyOwnedByOtherProgram ? c.Skip : null));
    }

    [Fact]
    public async Task S05_RemovalCheck_ServiceStillOursOnlyWhileTheCommandAndTheFolderHold()
    {
        using var rig = new Rig();
        rig.Game("g", "Game X");
        var (request, targets) = await rig.UninstallAsync("g");
        var scan = await rig.World.Scanner(rig.Provider).ScanAsync(request, null, TestContext.Current.CancellationToken);
        var service = Found(scan).Single(f => f.Target is ServiceTarget);
        var checks = new ServiceChecks(request.Index!, new OwnershipResolver(request.Index!, []), _ => false);
        var system = rig.World.Anchors.System;
        string? Check(string? command, ServiceKind kind = ServiceKind.OwnProcess) => ServiceLocations.Check(
            service, kind, command, checks, system.FileSystem, system.Environment, rig.World.Anchors.Normalizer, new ListLogger<ServiceRemovalChecks>());

        Assert.Null(Check(EacCommand));
        checks = checks with { IsShared = path => path.Value == $@"{Eac}\EasyAntiCheat.exe" };
        Assert.Equal("S-09", Check(EacCommand));
        checks = checks with { IsShared = _ => false };
        Assert.Equal("ObjectChanged", Check(@"C:\Tools\evil.exe"));
        Assert.Equal("ObjectChanged", Check($@"""{Eac}\EasyAntiCheat.exe"" -other"));
        Assert.Equal("ObjectChanged", Check(EacCommand, ServiceKind.Driver));
        Assert.NotNull(targets);
    }

    [Fact]
    public void Markers_BudgetAndLinks_Fail_Closed()
    {
        var files = new FakeFileSystem(new MutationLog(), TestClock.Create());
        files.AddDirectory(@"C:\Big");
        for (var i = 0; i < AntiCheatMarkers.MaxEntries + 1; i++)
        {
            files.AddFile($@"C:\Big\f{i}.bin");
        }

        files.AddDirectory(@"C:\Deep\a\b\c\d").AddFile(@"C:\Deep\a\b\c\d\EasyAntiCheat_Setup.exe");
        files.AddDirectory(@"C:\Other").AddFile(@"C:\Other\EasyAntiCheat_Setup.exe").AddDirectory(@"C:\Link").AddJunction(@"C:\Link\Real", @"C:\Other");
        files.AddDirectory(@"C:\Near\x").AddFile(@"C:\Near\x\EasyAntiCheat_Setup.exe");
        var ct = TestContext.Current.CancellationToken;

        Assert.False(AntiCheatMarkers.Scan(files, @"C:\Big", ct).Complete);
        Assert.Empty(AntiCheatMarkers.Scan(files, @"C:\Deep", ct).Hits); // depth 5 is out
        Assert.Empty(AntiCheatMarkers.Scan(files, @"C:\Link", ct).Hits); // a link is never entered
        Assert.Equal(@"x\EasyAntiCheat_Setup.exe", Assert.Single(AntiCheatMarkers.Scan(files, @"C:\Near", ct).Hits).Marker);
        Assert.False(AntiCheatMarkers.Scan(files, @"C:\Missing", ct).Complete);
    }
}

/// <summary>Logger category of the removal-time check in the tests.</summary>
internal sealed class ServiceRemovalChecks;
