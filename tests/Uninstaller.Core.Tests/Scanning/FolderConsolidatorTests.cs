using System.Diagnostics;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Scanning;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Scanning;

/// <summary>F-082 S-10 (FR-6..FR-10): whole / element-wise / if empty, excluded elements, sizes — through the scanner on fakes.</summary>
public sealed class FolderConsolidatorTests
{
    private const string Roaming = @"C:\Users\alice\AppData\Roaming";
    private const string Pf = @"C:\Program Files";
    private const string Steam = @"C:\Program Files (x86)\Steam";
    private const string Common = @"C:\Program Files (x86)\Steam\steamapps\common";

    private static Candidate Folder(ScanWorld world, string path, string program, Confidence confidence = Confidence.High, bool covers = true) =>
        new(world.Anchors.Folder(path), FindingGroup.Files, [new Evidence(EvidenceKind.PathInsideInstallRoot, confidence, new ProgramId(program), path, [new(EvidenceDataKeys.Root, path)], covers)]);

    [Fact]
    public async Task AC08_HighRootFiftyFilesFiveFolders_Whole()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", $@"{Pf}\Zorbix");
        for (var i = 0; i < 50; i++)
        {
            world.Anchors.Files.AddSizedFile($@"{Pf}\Zorbix\d{i % 5}\f{i}.bin", 2);
        }

        var root = Assert.Single((await world.LeftoversAsync(await world.CaptureAsync("z"))).Findings);

        Assert.Equal(ContentMode.Whole, root.Contents!.Mode);
        Assert.True(root.Contents.IsComplete);
        Assert.Equal(100, root.SizeBytes);
    }

    [Fact]
    public async Task S09_AC09_SharedDllInsideTheRoot_ElementWiseDllExcludedByS09()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", $@"{Pf}\Zorbix");
        world.Anchors.Files.AddSizedFile($@"{Pf}\Zorbix\shared.dll", 7).AddSizedFile($@"{Pf}\Zorbix\z.exe", 3);
        world.Anchors.System.Registry.AddValue(
            RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\SharedDLLs", $@"{Pf}\Zorbix\shared.dll", RegistryValue.DWord(3));

        var root = Assert.Single((await world.LeftoversAsync(await world.CaptureAsync("z"))).Findings);

        Assert.Equal(ContentMode.ElementWise, root.Contents!.Mode);
        var excluded = Assert.Single(root.Contents.Excluded);
        Assert.Equal($@"{Pf}\Zorbix\shared.dll", ScanWorld.Text(excluded.Target));
        Assert.Equal(ExclusionReason.SafetyRule, excluded.Reason);
        Assert.Equal("S-09", excluded.RuleCode);
        Assert.Equal(3, root.SizeBytes);
    }

    [Fact]
    public async Task EmptyHighFolderWhole_InaccessibleElementBlocksWhole()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", $@"{Pf}\Zorbix");
        world.Anchors.Add("q", "Quillon", $@"{Pf}\Quillon");
        world.Anchors.Files.AddDirectory($@"{Pf}\Zorbix").AddFile($@"{Pf}\Quillon\locked\x.bin").DenyAccess($@"{Pf}\Quillon\locked");

        var empty = Assert.Single((await world.LeftoversAsync(await world.CaptureAsync("z"))).Findings);
        var denied = Assert.Single((await world.LeftoversAsync(await world.CaptureAsync("q"))).Findings);

        Assert.Equal(ContentMode.Whole, empty.Contents!.Mode);
        Assert.Equal(0, empty.SizeBytes);
        Assert.Equal(ContentMode.ElementWise, denied.Contents!.Mode);
        Assert.False(denied.Contents.IsComplete);
        Assert.Equal(ExclusionReason.Inaccessible, Assert.Single(denied.Contents.Excluded).Reason);
    }

    [Fact]
    public async Task AC10_MediumNothingForeign_ElementWiseSelected()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix");
        world.Anchors.Files.AddFile($@"{Roaming}\Zorbix\a.ini");

        var finding = Assert.Single((await world.LeftoversAsync(await world.CaptureAsync("z"))).Findings);

        Assert.Equal(ContentMode.ElementWise, finding.Contents!.Mode);
        Assert.Empty(finding.Contents.Excluded);
        Assert.Empty(finding.Contents.WholeSubtrees); // not High: nothing inside qualifies as whole
        Assert.True(finding.IsSelectedByDefault);
    }

    [Fact]
    public async Task S05_S10_AC11_LauncherWithForeignGames_ElementWiseGamesExcludedAsRoots()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("steam", "Steam", Steam, publisher: "Valve");
        world.Anchors.Add("gx", "Game X", $@"{Common}\Game X");
        world.Anchors.Add("gy", "Game Y", $@"{Common}\Game Y");
        world.Anchors.Files.AddFile($@"{Steam}\steam.exe").AddFile($@"{Common}\Game X\x.exe").AddFile($@"{Common}\Game Y\y.exe");

        var result = await world.LeftoversAsync(await world.CaptureAsync("steam"));

        var steam = ScanWorld.At(result, Steam);
        Assert.Equal(ContentMode.ElementWise, steam!.Contents!.Mode);
        var roots = steam.Contents.Excluded.Where(e => e.Reason == ExclusionReason.ProgramRoot).Select(e => ScanWorld.Text(e.Target)).Order().ToList();
        Assert.Equal([$@"{Common}\Game X", $@"{Common}\Game Y"], roots);
        Assert.DoesNotContain(ScanWorld.All(result), f => ScanWorld.Text(f.Target).StartsWith(Common + @"\Game", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(steam.Contents.Excluded, e => ScanWorld.Text(e.Target) == $@"{Common}\Game X" && e.Programs.Single().Value == "gx");
    }

    [Fact]
    public async Task S05_S10_AC12_LauncherWithAdditionalGame_GameExcludedAndItsOwnUnselectedFinding()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("steam", "Steam", Steam, publisher: "Valve");
        world.Anchors.Add("gx", "Game X", $@"{Common}\Game X");
        world.Anchors.Files.AddFile($@"{Steam}\steam.exe").AddFile($@"{Common}\Game X\x.exe");
        var targets = await world.CaptureAsync("steam", "gx");

        var result = await world.LeftoversAsync(targets);

        var steam = ScanWorld.At(result, Steam);
        Assert.Equal(ContentMode.ElementWise, steam!.Contents!.Mode);
        Assert.Contains(steam.Contents.Excluded, e => ScanWorld.Text(e.Target) == $@"{Common}\Game X");
        var game = ScanWorld.At(result, $@"{Common}\Game X");
        Assert.Same(targets.Additional[0], game!.Owner);
        Assert.False(game.IsSelectedByDefault);
        Assert.DoesNotContain(steam.Children, c => ScanWorld.Text(c.Target).StartsWith($@"{Common}\Game X", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task S10_AC13_PublisherFolder_IfEmptyForeignSubfolderNeitherFindingNorExcluded()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("t", "Acme Viewer", publisher: "Acme Inc.");
        world.Anchors.Files.AddSizedFile(@"C:\ProgramData\Acme\Viewer\t.bin", 4).AddSizedFile(@"C:\ProgramData\Acme\Other\o.bin", 9);

        var result = await world.LeftoversAsync(await world.CaptureAsync("t"));

        var publisher = ScanWorld.At(result, @"C:\ProgramData\Acme");
        Assert.Equal(ContentMode.IfEmpty, publisher!.Contents!.Mode);
        Assert.Empty(publisher.Contents.Excluded);
        Assert.Equal(4, publisher.SizeBytes);
        Assert.Equal(@"C:\ProgramData\Acme\Viewer", ScanWorld.Text(Assert.Single(publisher.Children).Target));
        Assert.Null(ScanWorld.At(result, @"C:\ProgramData\Acme\Other"));
    }

    [Fact]
    public async Task S06_S10_AC15_KeyWithAConflictingSubkey_ElementWiseRestIncluded()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix");
        world.Anchors.Add("bar", "Barlow");
        var registry = world.Anchors.System.Registry;
        registry.AddValue(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Zorbix", "Lang", RegistryValue.String("en"))
            .AddKey(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Zorbix\Barlow")
            .AddKey(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Zorbix\Window");
        var key = new RegistryKeyTarget(world.Anchors.Normalizer.NormalizeRegistryKey(@"HKCU\Software\Zorbix", RegistryView.Registry64, PathInputKind.Literal).Value!);
        var provider = new TestProvider("k", new Candidate(key, FindingGroup.Registry, [new Evidence(EvidenceKind.UninstallEntryKey, Confidence.High, new ProgramId("z"), "k", coversContents: true)]));

        var finding = Assert.Single((await world.ScanAsync(await world.CaptureAsync("z"), provider)).Findings);

        Assert.Equal(ContentMode.ElementWise, finding.Contents!.Mode);
        var excluded = Assert.Single(finding.Contents.Excluded);
        Assert.Equal((@"HKCU\Software\Zorbix\Barlow", ExclusionReason.PossiblyOwnedByOtherProgram, "bar"), (ScanWorld.Text(excluded.Target), excluded.Reason, excluded.Programs.Single().Value));
        Assert.Equal([@"HKCU\Software\Zorbix\Window"], finding.Contents.WholeSubtrees.Select(ScanWorld.Text));
        Assert.Null(finding.SizeBytes);
    }

    [Fact]
    public async Task S03_AC16_P03_O2_QuarantineInsideTheFolder_ExcludedByS03NotWhole_CleanSiblingIsAWholeSubtree()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", $@"{Pf}\Zorbix");
        world.Anchors.Files.AddFile($@"{Pf}\Zorbix\Q\.uninstaller-quarantine").AddFile($@"{Pf}\Zorbix\Q\0193\backup.bin")
            .AddSizedFile($@"{Pf}\Zorbix\plugins\p.dll", 3);

        var root = Assert.Single((await world.LeftoversAsync(await world.CaptureAsync("z"))).Findings);

        Assert.Equal(ContentMode.ElementWise, root.Contents!.Mode);
        var excluded = Assert.Single(root.Contents.Excluded);
        Assert.Equal(($@"{Pf}\Zorbix\Q", "S-03"), (ScanWorld.Text(excluded.Target), excluded.RuleCode));
        Assert.Equal([$@"{Pf}\Zorbix\plugins"], root.Contents.WholeSubtrees.Select(ScanWorld.Text));
        Assert.Equal(3, root.SizeBytes);
    }

    [Fact]
    public async Task NestedFindingOfTheSameOwner_ItsOwnPlanFromItsSubtree()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", $@"{Pf}\Zorbix");
        world.Anchors.Files.AddSizedFile($@"{Pf}\Zorbix\data\d.bin", 5).AddSizedFile($@"{Pf}\Zorbix\z.bin", 1);
        var provider = new TestProvider("n", Folder(world, $@"{Pf}\Zorbix", "z"), Folder(world, $@"{Pf}\Zorbix\data", "z", Confidence.Medium));

        var root = Assert.Single((await world.ScanAsync(await world.CaptureAsync("z"), provider)).Findings);

        Assert.Equal((ContentMode.Whole, 6L), (root.Contents!.Mode, root.SizeBytes));
        var nested = Assert.Single(root.Children);
        Assert.Equal((ContentMode.ElementWise, 5L), (nested.Contents!.Mode, nested.SizeBytes));
    }

    [Fact]
    public async Task AC17_FolderRejectedByS03_NoFindingNoContainerCall()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix");
        var counting = new CountingGuard(world.Guard);
        world.GuardOverride = counting;

        var result = await world.ScanAsync(await world.CaptureAsync("z"), new TestProvider("p", Folder(world, Pf, "z")));

        Assert.Empty(result.Findings);
        Assert.Equal(0, counting.ContainerCalls);
    }

    [Fact]
    public async Task S05_FR08_FolderWithAForeignRootInside_RescuedAsContainerNeverWhole()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", $@"{Pf}\Zorbix");
        world.Anchors.Add("plug", "Plugin Hub", $@"{Pf}\Zorbix\Hub");
        world.Anchors.Files.AddFile($@"{Pf}\Zorbix\z.exe").AddFile($@"{Pf}\Zorbix\Hub\h.exe");
        var counting = new CountingGuard(world.Guard);
        world.GuardOverride = counting;

        var result = await world.ScanAsync(await world.CaptureAsync("z"), new TestProvider("p", Folder(world, $@"{Pf}\Zorbix", "z")));

        var root = Assert.Single(result.Findings);
        Assert.Equal(ContentMode.ElementWise, root.Contents!.Mode);
        Assert.Equal(ExclusionReason.ProgramRoot, Assert.Single(root.Contents.Excluded).Reason);
        Assert.Equal(1, counting.ContainerCalls);
    }

    [Fact]
    public async Task AC20_CancelledWhileWalkingAHundredThousandFiles_CancelledWithinOneSecond()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", $@"{Pf}\Zorbix");
        for (var d = 0; d < 100; d++)
        {
            for (var f = 0; f < 1000; f++)
            {
                world.Anchors.Files.AddSizedFile($@"{Pf}\Zorbix\d{d}\f{f}.bin", 1);
            }
        }

        using var cts = new CancellationTokenSource();
        var watch = new Stopwatch();
        world.Anchors.Files.OnOperation = (operation, path) =>
        {
            if (operation == FakeFileSystemOperation.EnumerateDirectory && path.EndsWith(@"\d3", StringComparison.OrdinalIgnoreCase) && !watch.IsRunning)
            {
                watch.Start();
                cts.Cancel();
            }
        };
        var request = await world.RequestAsync(await world.CaptureAsync("z"));

        var result = await world.Scanner(new TestProvider("p", Folder(world, $@"{Pf}\Zorbix", "z"))).ScanAsync(request, null, cts.Token);

        Assert.Equal(ScanStatus.Cancelled, result.Status);
        Assert.True(watch.ElapsedMilliseconds <= 1000, $"{watch.ElapsedMilliseconds} ms");
    }

    /// <summary>Counts EvaluateContainer calls (F-082 AC-17: only after an S05/ContainsOtherProgramRoot refusal).</summary>
    private sealed class CountingGuard(ISafetyGuard inner) : ISafetyGuard
    {
        private int _containerCalls;

        public int ContainerCalls => Volatile.Read(ref _containerCalls);

        public SafetyVerdict Evaluate(FindingTarget target, SafetyContext context) => inner.Evaluate(target, context);

        public SafetyVerdict EvaluatePath(string path, PathInputKind inputKind, bool isDirectory, SafetyContext context) =>
            inner.EvaluatePath(path, inputKind, isDirectory, context);

        public SafetyVerdict Recheck(FindingTarget target, SafetyContext context) => inner.Recheck(target, context);

        public SafetyVerdict EvaluateContainer(FileSystemTarget folder, SafetyContext context)
        {
            Interlocked.Increment(ref _containerCalls);
            return inner.EvaluateContainer(folder, context);
        }

        public SafetyVerdict ValidateQuarantineFolder(string candidate) => inner.ValidateQuarantineFolder(candidate);

        public SafetyVerdict? FindSharedUse(NormalizedPath file, SafetyContext context, bool isRecheck) => inner.FindSharedUse(file, context, isRecheck);
    }
}
