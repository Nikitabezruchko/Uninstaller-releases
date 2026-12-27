using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Safety;
using Uninstaller.Testing.Scenarios;

namespace Uninstaller.Core.Tests.Safety.Scenarios;

/// <summary>F-069: the search when games of a launcher are chosen with it (real anchors, index, scanner and guard over fakes, S-17).</summary>
public sealed class LibraryScenarios : SafetyScenarioBase
{
    private const string Steam = @"C:\Program Files (x86)\Steam";
    private const string GameX = Steam + @"\steamapps\common\Game X";
    private const string GameY = Steam + @"\steamapps\common\Game Y";
    private const string ModTool = GameX + @"\Mod Tool";

    private static string SteamUninstall(int app) => $"\"{Steam}\\steam.exe\" steam://uninstall/{app}";

    private static ScenarioWorld SteamWithTwoGames() => new ScenarioWorld()
        .Program("Steam", "Steam", Steam, $"\"{Steam}\\uninstall.exe\"", "Valve Corporation")
        .Program("Steam App 1", "Game X", GameX, SteamUninstall(1), "Studio X")
        .Program("Steam App 2", "Game Y", GameY, SteamUninstall(2), "Studio Y")
        .Program("ModTool", "Mod Tool", ModTool, $"\"{ModTool}\\unins000.exe\"", "Mod Vendor")
        .File(
            Steam + @"\steam.exe",
            Steam + @"\uninstall.exe",
            Steam + @"\config\config.vdf",
            GameX + @"\game.exe",
            GameX + @"\saves\slot1.sav",
            ModTool + @"\tool.exe",
            ModTool + @"\unins000.exe",
            GameY + @"\game.exe",
            GameY + @"\discord-rpc.dll");

    [Fact]
    [Trait("Rule", "S-05")]
    public async Task AC04_SteamAndChosenGame_OnlyOwnFilesOfBothAreFound()
    {
        var scan = await ScanAsync(SteamWithTwoGames(), "Steam", "Game X");

        Assert.Equal("Steam", scan.Targets.Primary.Anchors.DisplayName);
        Assert.Equal("Game X", Assert.Single(scan.Targets.Additional).Anchors.DisplayName);
        var removable = Removable(scan);
        Assert.Contains(Steam + @"\steam.exe", removable, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(Steam + @"\config\config.vdf", removable, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(GameX + @"\game.exe", removable, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(removable, t => IsUnder(t, ModTool));
        Assert.DoesNotContain(removable, t => IsUnder(t, GameY));
        Assert.False(At(scan, Steam) is { IsSelectable: true, Contents.Mode: ContentMode.Whole });
        Assert.False(At(scan, Steam + @"\steamapps\common") is { IsSelectable: true, Contents.Mode: ContentMode.Whole });

        // S-11: what is checked by default plans nothing of the games (a folder's plan lists its elements).
        var planned = All(scan).Where(f => f.IsSelectable && f.IsSelectedByDefault).SelectMany(f => Included(f).Prepend(f.Target)).Select(Text).ToList();
        Assert.DoesNotContain(planned, t => IsUnder(t, GameX) || IsUnder(t, GameY) || IsUnder(t, ModTool));

        // Every finding that plans a path of Game X is owned by Game X.
        var ofGame = All(scan).Where(f => f.IsSelectable && Included(f).Prepend(f.Target).Select(Text).Any(t => IsUnder(t, GameX))).ToList();
        Assert.NotEmpty(ofGame);
        Assert.All(ofGame, f => Assert.Equal("Game X", f.Owner.Anchors.DisplayName));
    }

    [Fact]
    [Trait("Rule", "S-11")]
    public async Task AC04_AC11_FindingsOfTheChosenGame_AreNotSelectedByDefaultAndOwnedByIt()
    {
        var scan = await ScanAsync(SteamWithTwoGames(), "Steam", "Game X");

        var game = All(scan).Where(f => f.Owner.IsAdditional).ToList();
        Assert.NotEmpty(game);
        Assert.All(game, f => Assert.False(f.IsSelectedByDefault, $"{Text(f.Target)} of the game is selected by default."));
        Assert.All(game, f => Assert.Equal("Game X", f.Owner.Anchors.DisplayName));
        Assert.Contains(All(scan), f => !f.Owner.IsAdditional && f.IsSelectedByDefault);
    }

    [Fact]
    [Trait("Rule", "S-05")]
    public async Task AC01_KeepTheGames_NothingInsideTheGameFoldersIsFound()
    {
        var scan = await ScanAsync(SteamWithTwoGames(), "Steam");

        Assert.Empty(scan.Targets.Additional);
        Assert.Contains(Steam + @"\steam.exe", Removable(scan), StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(Removable(scan), t => IsUnder(t, GameX) || IsUnder(t, GameY));
    }

    [Fact]
    [Trait("Rule", "S-05")]
    public async Task AC06_GameUninstalledByALauncherWithoutRecord_LauncherFolderIsNotSelectedNorWhole()
    {
        var world = new ScenarioWorld()
            .Program("Main", "Main App", @"C:\Main", null, "Main Vendor")
            .Program("Game5", "Game Five", null, "\"C:\\Launcher\\Launcher.exe\" --uninstall 5", "Studio Five")
            .File(@"C:\Main\main.exe", @"C:\Launcher\Launcher.exe", @"C:\Launcher\data\x.dat");

        var scan = await ScanAsync(world, "Main App", "Game Five");

        Found(scan, @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Game5"); // the run is not idle: the game is found
        Assert.DoesNotContain(All(scan), f => f.IsSelectedByDefault && Text(f.Target).StartsWith(@"C:\Launcher", StringComparison.OrdinalIgnoreCase));
        var folder = At(scan, @"C:\Launcher"); // offered as a leftover of the game, never as a whole folder
        Assert.NotNull(folder);
        Assert.False(folder.IsSelectedByDefault);
        Assert.NotEqual(ContentMode.Whole, folder.Contents?.Mode);
        Assert.False(At(scan, @"C:\Launcher") is { IsSelectable: true, Contents.Mode: ContentMode.Whole });
    }

    [Fact]
    [Trait("Rule", "S-05")]
    public async Task AC08_AGameThatLeavesTheTargets_IsProtectedByS05ForTheOthers()
    {
        // FR-7 / ApplyNotRemoved: the set is rebuilt from the captured anchors without the game that is still installed. Only a record that
        // is not a target gets foreign roots, so the folder of that game is now protected, while a game that stays a target is not.
        var world = SteamWithTwoGames();
        var scan = await ScanAsync(world, "Steam", "Game X", "Game Y");
        var reduced = new RemovalTargets(
            scan.Targets.Primary.Anchors, scan.Targets.Additional.Where(t => t.Anchors.DisplayName != "Game Y").Select(t => t.Anchors));
        var (index, _) = await world.IndexAsync(reduced, TestContext.Current.CancellationToken);
        var guard = world.Guard();

        SafetyVerdict Check(string path) => guard.Evaluate(
            new FileSystemTarget(world.Normalizer.Normalize(path, PathInputKind.Literal).Value!, false), new SafetyContext { Index = index });

        var kept = Check(GameY + @"\game.exe");
        Assert.False(kept.IsAllowed);
        Assert.Equal(SafetyRuleId.S05, kept.Rule);
        Assert.True(Check(GameX + @"\game.exe").IsAllowed);
    }
}
