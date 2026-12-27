using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Tests.Scanning;

namespace Uninstaller.Core.Tests.Safety.Scenarios;

/// <summary>
/// Leftover-search scenarios of the F-087 suite (F-029 AC-25, F-030 AC-17, F-082 AC-21) not already written as S-named tests next to
/// their feature (FileLeftoverProviderTests, RegistryLeftoverProviderTests, FolderConsolidatorTests, FindingAssemblerTests).
/// </summary>
public sealed class LeftoverSafetyScenarioTests
{
    private const string Steam = @"C:\Program Files (x86)\Steam";
    private const string GameX = $@"{Steam}\steamapps\common\Game X";
    private const string AnchorRoaming = @"C:\Users\alice\AppData\Roaming";

    /// <summary>F-030 AC-17: two programs with one folder — a key whose value points into the shared folder conflicts with the other.</summary>
    [Fact]
    public async Task S06_KeyValuePointsIntoAFolderSharedWithAForeignProgram_Skipped()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", @"C:\Program Files\Shared");
        world.Anchors.Add("q", "Quillon", @"C:\Program Files\Shared");
        world.Anchors.System.Registry.AddValue(
            RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Zorbix", "Path", RegistryValue.String(@"C:\Program Files\Shared\data"));

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        var key = ScanWorld.At(result, @"HKCU\Software\Zorbix");
        Assert.Equal(FindingGroup.Skipped, key!.Group);
        Assert.Contains(key.SkipReason!.Programs, p => p.Id.Value == "q");
        Assert.DoesNotContain(ScanWorld.All(result), f => f.IsSelectable);
    }

    /// <summary>F-030 AC-8 (S-04): a foreign Uninstall record named like the target is never a finding.</summary>
    [Fact]
    public async Task S04_ForeignUninstallRecordNamedLikeTheTarget_NotAFinding()
    {
        using var world = new ScanWorld();
        const string uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        world.Anchors.Add("z", "Zorbix");
        world.Anchors.Add("helper", "Zorbix Helper", keys: [$@"HKLM\{uninstall}\Zorbix"]);
        world.Anchors.System.Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{uninstall}\Zorbix", "DisplayName", RegistryValue.String("Zorbix Helper"));

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        Assert.Null(ScanWorld.At(result, $@"HKLM\{uninstall}\Zorbix"));
    }

    /// <summary>P-20 (P-12 safety O-2, T-14): a one-word name without the publisher word is Low directly in a location, Medium inside
    /// the publisher folder.</summary>
    [Fact]
    public async Task S07_OneWordVariantDirectlyInALocation_LowAndNotSelected()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix Vantage", publisher: "Zorbix");
        world.Anchors.Files.AddFile($@"{AnchorRoaming}\Vantage\a").AddFile($@"{AnchorRoaming}\Zorbix\Vantage\a");
        world.Anchors.System.Registry.AddValue(
            RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Vantage", "a", RegistryValue.String("1"));

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        foreach (var target in (string[])[$@"{AnchorRoaming}\Vantage", @"HKCU\Software\Vantage"])
        {
            var generic = ScanWorld.At(result, target)!;
            Assert.Equal(Confidence.Low, generic.Confidence);
            Assert.False(generic.IsSelectedByDefault);
        }

        Assert.Equal(Confidence.Medium, ScanWorld.At(result, $@"{AnchorRoaming}\Zorbix\Vantage")!.Confidence);
    }

    /// <summary>P-20: the lower level is for candidates of targets only — a foreign program still claims the generic folder (S-06).</summary>
    [Fact]
    public async Task S06_OneWordVariantUsedByAForeignProgram_StillSkipped()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix Vantage", publisher: "Zorbix");
        world.Anchors.Add("a", "Lenovo Vantage", publisher: "Lenovo");
        world.Anchors.Files.AddFile($@"{AnchorRoaming}\Vantage\a");

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        Assert.Equal(FindingGroup.Skipped, ScanWorld.At(result, $@"{AnchorRoaming}\Vantage")!.Group);
    }

    /// <summary>P-20 (P-12 T-11, review R1-1; F-030 FR-2): an Uninstall key that is a registry link is not a candidate.</summary>
    [Fact]
    public async Task S13_UninstallKeyOfTheTargetIsALink_NotAFinding()
    {
        using var world = new ScanWorld();
        const string uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        world.Anchors.Add("z", "Zorbix", keys: [$@"HKLM\{uninstall}\Zorbix"]);
        world.Anchors.System.Registry
            .AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Other", "a", RegistryValue.String("1"))
            .AddLink(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{uninstall}\Zorbix", @"\REGISTRY\MACHINE\SOFTWARE\Other");

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        Assert.Empty(ScanWorld.All(result));
    }

    /// <summary>P-20: a key finding that is a link is never walked — no plan, as for a folder link.</summary>
    [Fact]
    public async Task S13_KeyFindingIsALink_ContentsAreNotWalked()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix");
        world.Anchors.System.Registry
            .AddValue(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Other", "a", RegistryValue.String("1"))
            .AddLink(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Zorbix", $@"\REGISTRY\USER\{world.Anchors.System.Environment.CurrentUserSid}\Software\Other");
        var path = world.Anchors.Normalizer.NormalizeRegistryKey(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Zorbix", PathInputKind.Literal).Value!;
        var evidence = new Evidence(EvidenceKind.UninstallEntryKey, Confidence.High, new ProgramId("z"), "test", coversContents: true);

        var result = await world.ScanAsync(
            await world.CaptureAsync("z"),
            new TestProvider("a", new Candidate(new RegistryKeyTarget(path), FindingGroup.Registry, [evidence])));

        var key = Assert.Single(ScanWorld.All(result));
        Assert.Null(key.Contents);
    }

    /// <summary>F-029 AC-25: removing a game of the Steam library — the game folder is a finding, nothing of Steam is selectable.</summary>
    [Fact]
    public async Task S05_GameOfTheSteamLibraryRemoved_GameFolderFoundSteamUntouched()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("steam", "Steam", Steam);
        world.Anchors.Add("gx", "Game X", GameX);
        world.Anchors.Files.AddFile($@"{Steam}\steam.exe").AddFile($@"{GameX}\x.exe").AddFile($@"{Steam}\steamapps\common\Game Y\y.exe");

        var result = await world.LeftoversAsync(await world.CaptureAsync("gx"));

        var game = ScanWorld.At(result, GameX);
        Assert.True(game!.IsSelectable);
        Assert.Equal(ContentMode.Whole, game.Contents!.Mode);
        Assert.All(ScanWorld.All(result), f => Assert.StartsWith(GameX, ScanWorld.Text(f.Target), StringComparison.OrdinalIgnoreCase));
    }
}
