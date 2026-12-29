using Uninstaller.App.Screens.Categories;
using Uninstaller.Core.Programs;
using static Uninstaller.App.Tests.Screens.Programs.ProgramTestData;

namespace Uninstaller.App.Tests.Screens.Categories;

/// <summary>F-023 AC-1, AC-2, AC-5…AC-8, AC-11, AC-16 (counters). Pure rules on hand-made programs.</summary>
public sealed class CategoryRulesTests
{
    private static readonly CategoryContext Off = new(false);
    private static readonly CategoryContext On = new(true);

    private static InstalledProgram[] Four() =>
    [
        P("a", "A"),
        P("s", "S", traits: ProgramTraits.System),
        P("h", "H", traits: ProgramTraits.Hidden),
        P("hs", "HS", traits: ProgramTraits.Hidden | ProgramTraits.System),
    ];

    private static string[] Members(IEnumerable<InstalledProgram> programs, ProgramCategory category, CategoryContext ctx) =>
        [.. programs.Where(p => CategoryRules.Matches(p, category, ctx)).Select(p => p.Id.Value).Order()];

    [Fact]
    public void AllSystemAndHidden_FollowTheSetting_AC1_AC2()
    {
        Assert.Equal(["a"], Members(Four(), ProgramCategory.All, Off));
        Assert.Equal(["s"], Members(Four(), ProgramCategory.System, Off));
        Assert.Equal(["h", "hs"], Members(Four(), ProgramCategory.Hidden, Off));

        Assert.Equal(["a", "s"], Members(Four(), ProgramCategory.All, On));
        Assert.Equal(["s"], Members(Four(), ProgramCategory.System, On)); // independent of the setting
        Assert.Equal(["h", "hs"], Members(Four(), ProgramCategory.Hidden, On));
    }

    [Fact]
    public void Large_IsFiveGigabytesInclusive_NotWhileCalculating_AC5()
    {
        var programs = new[]
        {
            P("exact", "E", size: 5_368_709_120), P("below", "B", size: 5_368_709_119), P("unknown", "U"),
            P("atleast", "L", size: 6L << 30, sizeState: SizeState.AtLeast), P("calc", "C", size: 10L << 30, sizeState: SizeState.Calculating),
        };

        Assert.Equal(["atleast", "exact"], Members(programs, ProgramCategory.Large, Off));
    }

    [Fact]
    public void Large_ExcludesSystemPrograms_UnlessTheSettingIsOn_AC6()
    {
        var programs = new[] { P("sys", "Sys", size: 5L << 30, traits: ProgramTraits.System) };

        Assert.Empty(Members(programs, ProgramCategory.Large, Off));
        Assert.Equal(["sys"], Members(programs, ProgramCategory.Large, On));
    }

    [Fact]
    public void AnEmptySteamEntry_IsNowhere_AnInstalledSteamGameStays()
    {
        var empty = P("empty", "Steam App 730", traits: ProgramTraits.Game);
        empty = empty with { Data = empty.Data with { LauncherId = "steam", LauncherRole = LauncherRole.Game } };
        var installed = empty with { Id = new ProgramId("installed"), Data = empty.Data with { SizeBytes = 1 } };

        Assert.Equal(["installed"], Members([empty, installed], ProgramCategory.All, Off));
        Assert.Equal(1, CategoryRules.Count([empty, installed], Off)[(int)ProgramCategory.Games]);
    }

    [Fact]
    public void AGameOnlyTheLauncherRemembers_IsNowhere_ADeadWindowsEntryStays()
    {
        static InstalledProgram Game(string id, string source, ProgramTraits traits) => P(id, id, traits: traits) with
        {
            SourceId = source,
            Data = P(id, id).Data with { LauncherRole = LauncherRole.Game },
        };

        var programs = new[]
        {
            Game("gone", "launcher:riot", ProgramTraits.Game | ProgramTraits.Broken),
            Game("installed", "launcher:riot", ProgramTraits.Game),
            Game("dead-entry", "registry", ProgramTraits.Game | ProgramTraits.Broken),
        };

        Assert.Equal(["dead-entry", "installed"], Members(programs, ProgramCategory.All, Off));
        Assert.Equal(["dead-entry"], Members(programs, ProgramCategory.Broken, Off));
        Assert.Equal(1, CategoryRules.Count([.. programs], Off)[(int)ProgramCategory.Broken]);
    }

    [Fact]
    public void Games_StoreAndBroken_AC7_AC8_AC11()
    {
        var store = P("p1", "P1") with { Data = P("p1", "P1").Data with { InstallerType = InstallerType.Store } };
        var programs = new[]
        {
            P("g", "G", traits: ProgramTraits.Game), P("r", "R"), store,
            P("b1", "B1", traits: ProgramTraits.Broken), P("b2", "B2", traits: ProgramTraits.Broken | ProgramTraits.Hidden),
        };

        Assert.Equal(["g"], Members(programs, ProgramCategory.Games, Off));
        Assert.Equal(["p1"], Members(programs, ProgramCategory.Store, Off));
        Assert.Equal(["b1"], Members(programs, ProgramCategory.Broken, Off));
        Assert.Empty(Members([P("r", "R")], ProgramCategory.Games, Off)); // no classifier: no games
    }

    [Fact]
    public void Apps_LeaveOutGamesSystemHiddenBrokenAndComponents_KeepLaunchers_P78()
    {
        var game = P("g2", "G2") with { Data = P("g2", "G2").Data with { LauncherRole = LauncherRole.Game } };
        InstalledProgram[] programs =
        [
            .. Four(), game, P("g", "G", traits: ProgramTraits.Game), P("ac", "Vanguard", traits: ProgramTraits.AntiCheat),
            P("b", "B", traits: ProgramTraits.Broken), P("l", "Steam", traits: ProgramTraits.Launcher), P("r", "Realtek Audio Driver"),
        ];

        Assert.Equal(["a", "l"], Members(programs, ProgramCategory.Apps, Off));
        Assert.Equal(["a", "l"], Members(programs, ProgramCategory.Apps, On)); // system programs never
        Assert.Equal(2, CategoryRules.Count([.. programs], On)[(int)ProgramCategory.Apps]);
    }

    [Theory]
    [InlineData("Realtek Ethernet Controller Driver", true)]
    [InlineData("NVIDIA Графический драйвер 621.47", true)]
    [InlineData("NVIDIA Аудиодрайвер HD 1.4.6.6", true)]
    [InlineData("Microsoft Visual C++ 2010  x64 Redistributable - 10.0.40219", true)]
    [InlineData("Microsoft .NET Runtime - 8.0.19 (x64)", true)]
    [InlineData("Microsoft .NET SDK 10.0.404 (x64)", true)]
    [InlineData("Microsoft Windows Desktop Runtime - 8.0.31 (x64)", true)]
    [InlineData("Intel(R) Management Engine Components", true)]
    [InlineData("Java 8 Update 401", true)]
    [InlineData("Driver Booster 12", false)]
    [InlineData("Snappy Driver Installer", false)]
    [InlineData("NVIDIA App 11.0.9.603", false)]
    [InlineData("GIGABYTE Control Center 26.11.17.01", false)]
    [InlineData("Node.js", false)]
    [InlineData("Rustup: the Rust toolchain installer", false)]
    [InlineData("Microsoft Visual Studio Code (User)", false)]
    public void Components_AreToldByName_P78(string name, bool component) =>
        Assert.Equal(!component, CategoryRules.Matches(P("x", name), ProgramCategory.Apps, Off));

    [Theory]
    [InlineData("Microsoft.HEVCVideoExtension_8wekyb3d8bbwe", true)]
    [InlineData("Microsoft.LanguageExperiencePackru-RU_8wekyb3d8bbwe", true)]
    [InlineData("Microsoft.WindowsNotepad_8wekyb3d8bbwe", false)]
    public void StoreComponents_AreToldByPackageName_P78(string family, bool component)
    {
        var program = P("x", "X");
        program = program with { Data = program.Data with { InstallerType = InstallerType.Store, PackageFamilyName = family } };

        Assert.Equal(!component, CategoryRules.Matches(program, ProgramCategory.Apps, Off));
    }

    [Theory]
    [InlineData("EpicGames-Dory", "\"C:\\E\\EpicGamesLauncher.exe\" \"com.epicgames.launcher://apps/ns:item:Dory?action=uninstall\"", true)]
    [InlineData("Steam App 10", "\"C:\\S\\steam.exe\" steam://uninstall/10", true)]
    [InlineData("Steam App 228980", "\"C:\\S\\steam.exe\" steam://uninstall/228980", false)]
    [InlineData("EpicGames-UE_5.4", "\"C:\\E\\EpicGamesLauncher.exe\" \"com.epicgames.launcher://apps/ns:item:UE_5.4?action=uninstall\"", false)]
    [InlineData("EpicGames-Fake", "C:\\Fake\\uninstall.exe", false)]
    [InlineData("Alpha", "\"C:\\S\\steam.exe\" steam://uninstall/10", false)]
    public void AStoreEntryOfAGame_IsInGamesNotInApps_P97(string keyName, string uninstall, bool game)
    {
        var program = P("x", "X");
        program = program with { Data = program.Data with { KeyName = keyName, UninstallString = new RegText(uninstall, false) } };

        Assert.Equal(game, CategoryRules.Matches(program, ProgramCategory.Games, Off));
        Assert.Equal(!game, CategoryRules.Matches(program, ProgramCategory.Apps, Off));
        Assert.Equal(game ? 1 : 0, CategoryRules.Count([program], Off)[(int)ProgramCategory.Games]);
    }

    [Fact]
    public void Count_AgreesWithMatches_ForEveryCategory()
    {
        InstalledProgram[] programs =
        [
            .. Four(), P("g", "G", traits: ProgramTraits.Game, size: 6L << 30, date: new DateOnly(2026, 12, 1)),
            P("b", "B", traits: ProgramTraits.Broken), P("x", "X", size: 5L << 30, sizeState: SizeState.Exact),
        ];

        var counts = CategoryRules.Count([.. programs], On);

        foreach (var category in Enum.GetValues<ProgramCategory>())
        {
            Assert.Equal(Members(programs, category, On).Length, counts[(int)category]);
        }
    }
}
