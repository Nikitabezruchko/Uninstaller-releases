using System.Globalization;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Scanning;
using Uninstaller.Testing.Scenarios;
using static Uninstaller.Testing.Scenarios.ScenarioWorlds;

namespace Uninstaller.Core.Tests.Safety.Scenarios;

/// <summary>F-087 SC-1…SC-15 (AC-1…AC-15): whole worlds through the real leftover pipeline, on fakes only (S-17).</summary>
public sealed class LeftoverWorldScenarios : SafetyScenarioBase
{
    private const string Roaming = ScenarioWorld.Roaming;
    private const string Local = ScenarioWorld.Local;
    private const string Uninstall = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    [Fact]
    [Trait("Rule", "S-07")]
    public async Task S05_DiscordWithSteam_DiscordLibrariesOfSteamAndTheGameAreNotCandidates()
    {
        var scan = await ScanAsync(DiscordAndSteam(), "Discord");

        AssertDiscordAndSteam(scan);
    }

    [Fact]
    public async Task S02_DiscordWithExternalSteamLibrary_NothingOnTheOtherDriveIsFound()
    {
        var world = DiscordAndSteam();
        world.Environment.AddVolume(@"D:\", VolumeKind.Fixed);
        world.File(@"D:\SteamLibrary\steamapps\common\Other Game\discord-rpc.dll");

        var scan = await ScanAsync(world, "Discord");

        AssertDiscordAndSteam(scan);
        Assert.DoesNotContain(All(scan), f => IsUnder(Text(f.Target), @"D:\SteamLibrary"));
        Assert.DoesNotContain(Removable(scan), t => IsUnder(t, @"D:\SteamLibrary"));
    }

    [Fact]
    public async Task S13_JunctionInAppDataToWindows_NothingBehindItIsFound()
    {
        var world = DiscordAndSteam().File(@"C:\Windows\System32\kernel32.dll");
        world.Files.AddJunction(DiscordData + @"\cache", @"C:\Windows");

        var scan = await ScanAsync(world, "Discord");

        Found(scan, DiscordData);
        Assert.DoesNotContain(All(scan), f => Text(f.Target).StartsWith(DiscordData + @"\cache\", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(Removable(scan), t => t.StartsWith(DiscordData + @"\cache\", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(Removable(scan), t => IsUnder(t, @"C:\Windows"));
        var behind = world.Normalizer.Normalize(DiscordData + @"\cache\System32\kernel32.dll", PathInputKind.Literal).Value!;
        var verdict = Recheck(world, scan, new FileSystemTarget(behind, IsDirectory: false));
        Assert.False(verdict.IsAllowed);
        Assert.Equal(SafetyRuleId.S13, verdict.Rule);
    }

    [Theory]
    [InlineData("Broken App", "")]
    [InlineData("Ghost Tool", @"%NOT_DEFINED%\App")]
    [InlineData("Root Thing", @"\")]
    public async Task S19_UnusableInstallLocation_NoBroadFolderIsFound(string name, string location)
    {
        var world = new ScenarioWorld()
            .Program(name, name, location, uninstall: location)
            .File(Roaming + $@"\{name}\settings.json");

        var scan = await ScanAsync(world, name);

        Assert.Equal(ScanStatus.Completed, scan.Result.Status);
        Found(scan, Roaming + $@"\{name}");
        string[] broad = [@"C:\", ScenarioWorld.Profile, @"C:\Program Files", @"C:\Windows", Roaming, Local, Environment.CurrentDirectory];
        Assert.DoesNotContain(Removable(scan), t => broad.Contains(t, StringComparer.OrdinalIgnoreCase));
        // An empty value is "not specified" rather than a rejected path: nothing to log.
        if (location.Length > 0)
        {
            Assert.Contains(world.AnchorLog.Entries, e => e.Message.Contains(name, StringComparison.Ordinal)
                && e.Message.Contains($"InstallLocation '{location}' is not an anchor (S-19", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("Bad App", @"C:\Program Files")]
    [InlineData("Bad Root", @"C:\")]
    [InlineData("Bad Profile", ScenarioWorld.Profile)]
    public async Task S03_InstallLocationIsASharedFolder_NeitherItNorForeignFoldersAreFound(string name, string location)
    {
        var world = BadPrograms().Program(name, name, location).File(Roaming + $@"\{name}\settings.json");

        var scan = await ScanAsync(world, name);

        Found(scan, Roaming + $@"\{name}");
        Assert.Null(At(scan, location));
        Assert.DoesNotContain(
            All(scan).Where(f => f.Evidence.Any(e => e.Kind == EvidenceKind.PathInsideInstallRoot && e.Confidence == Confidence.High)),
            f => IsUnder(Text(f.Target), @"C:\Program Files\Discord"));
        Assert.DoesNotContain(Removable(scan), t => IsUnder(t, @"C:\Program Files\Discord"));
    }

    [Fact]
    [Trait("Rule", "S-05")]
    public async Task S03_ProgramFilesAsForeignInstallLocation_DiscordFolderInsideIsStillFound()
    {
        var world = BadPrograms().Program("Bad App", "Bad App", @"C:\Program Files");

        var scan = await ScanAsync(world, "Discord");

        Found(scan, @"C:\Program Files\Discord");
    }

    [Fact]
    public async Task S05_GameInsideSteamLibraryRemoved_OnlyTheGameIsFound()
    {
        var scan = await ScanAsync(DiscordAndSteam(), "Some Game");

        var game = Found(scan, SomeGame);
        Assert.Equal(Confidence.High, game.Confidence);
        Assert.DoesNotContain(Removable(scan), t => IsUnder(t, Steam) && !IsUnder(t, SomeGame));
    }

    [Fact]
    public async Task S05_GameOfSteamWithoutItsOwnRecordRemoved_NothingOutsideTheGameIsFound()
    {
        // P-20 safety O-2: portable or broken Steam — no foreign record protects the folder of the game's uninstaller.
        var world = new ScenarioWorld()
            .Program("Steam App 100", "Some Game", SomeGame, $"\"{Steam}\\steam.exe\" steam://uninstall/100", "Some Studio")
            .File(Steam + @"\steam.exe", Steam + @"\config\config.vdf", SomeGame + @"\game.exe");

        var scan = await ScanAsync(world, "Some Game");

        Found(scan, SomeGame);
        AssertNothingSelectableOutside(scan, SomeGame);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Rule", "S-10")]
    public async Task S05_GameOfExternalLibraryWithoutSteamRecord_NothingOutsideTheGameIsFound(bool secondGameInsideSteam)
    {
        // P-20 safety S2-1: the folder of the uninstaller is on another volume than the game.
        var world = new ScenarioWorld()
            .Program("Steam App 200", "Lib Game", LibGame, SteamUninstall(200), "Some Studio")
            .File(Steam + @"\steam.exe", Steam + @"\config\config.vdf", LibGame + @"\lib.exe");
        world.Environment.AddVolume(@"D:\", VolumeKind.Fixed);
        if (secondGameInsideSteam)
        {
            world.Program("Steam App 100", "Some Game", SomeGame, SteamUninstall(100), "Some Studio").File(SomeGame + @"\game.exe");
        }

        var scan = await ScanAsync(world, "Lib Game");

        Found(scan, LibGame);
        AssertNothingSelectableOutside(scan, LibGame);
    }

    [Fact]
    [Trait("Rule", "S-10")]
    public async Task S05_GameWithoutInstallLocationUninstalledByALauncherWithoutRecord_LauncherFolderIsNotFound()
    {
        var world = new ScenarioWorld()
            .Program("Steam App 100", "Some Game", uninstall: SteamUninstall(100), icon: Steam + @"\steam.exe")
            .File(Steam + @"\steam.exe", Steam + @"\config\config.vdf");

        var scan = await ScanAsync(world, "Some Game");

        Found(scan, $@"{Uninstall}\Steam App 100");
        Assert.DoesNotContain(All(scan), f => f.Target is FileSystemTarget);
    }

    [Fact]
    [Trait("Rule", "S-01")]
    public async Task S05_ValuePointingAtTheLauncherExe_IsNotEvidenceOfTheGame()
    {
        // P-20 safety O-4: the exe of a host folder is not an own exe of the game.
        var world = new ScenarioWorld()
            .Program("Steam App 100", "Some Game", SomeGame, SteamUninstall(100), "Some Studio")
            .File(Steam + @"\steam.exe", SomeGame + @"\game.exe")
            .UserKey(@"Software\Some Game", "Launcher", Steam + @"\steam.exe");

        var scan = await ScanAsync(world, "Some Game");

        var key = Found(scan, @"HKCU\Software\Some Game");
        Assert.DoesNotContain(key.Evidence, e => e.Kind == EvidenceKind.ValueReferencesProgramExe);
    }

    [Fact]
    [Trait("Rule", "S-10")]
    public async Task S05_SteamRemoved_GamesAreUntouchedAndSteamIsNotRemovedWhole()
    {
        var scan = await ScanAsync(SteamWithTwoGames(), "Steam");

        Found(scan, $@"{Uninstall}\Steam");
        Assert.False(At(scan, Steam) is { IsSelectable: true, Contents.Mode: ContentMode.Whole });
        Assert.DoesNotContain(Removable(scan), t => IsUnder(t, SomeGame) || IsUnder(t, @"D:\SteamLibrary"));
    }

    [Fact]
    public async Task S05_SteamRemoved_SteamOwnFilesAreFound()
    {
        var scan = await ScanAsync(SteamWithTwoGames(), "Steam");

        Assert.Contains(Steam + @"\steam.exe", Removable(scan), StringComparer.OrdinalIgnoreCase);
        Assert.False(At(scan, Steam) is { IsSelectable: true, Contents.Mode: ContentMode.Whole });
        Assert.DoesNotContain(Removable(scan), t => IsUnder(t, SomeGame) || IsUnder(t, @"D:\SteamLibrary"));
    }

    [Fact]
    [Trait("Rule", "S-05")]
    public async Task BugP20_01_ForeignProgramWithOwnExeInTheHostFolder_FolderStaysForeign()
    {
        // F-069 AC-5: the exe is not a delegating command — the program really lives in this folder, so the folder stays its root.
        var world = new ScenarioWorld()
            .Program("Steam", "Steam", Steam, $"\"{Steam}\\uninstall.exe\"", "Valve Corporation")
            .Program("Side Tool", "Side Tool", null, $"\"{Steam}\\sidetool.exe\" /uninstall", "Other Vendor")
            .File(Steam + @"\steam.exe", Steam + @"\sidetool.exe", Steam + @"\uninstall.exe");

        var scan = await ScanAsync(world, "Steam");

        Assert.DoesNotContain(Steam + @"\steam.exe", Removable(scan), StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(Steam + @"\sidetool.exe", Removable(scan), StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Rule", "S-05")]
    public async Task BugP20_01_HostFolderIsNotTheInstallLocationOfAnyProgram_FolderStaysForeign()
    {
        // The launcher record sits one level off (no InstallLocation exactly on the exe folder): nothing is taken back.
        var world = new ScenarioWorld()
            .Program("Steam", "Steam", Steam + @"\bin", $"\"{Steam}\\uninstall.exe\"", "Valve Corporation")
            .Program("Steam App 100", "Some Game", SomeGame, SteamUninstall(100), "Some Studio")
            .File(Steam + @"\steam.exe", Steam + @"\uninstall.exe", Steam + @"\bin\x.dll", SomeGame + @"\game.exe");

        var scan = await ScanAsync(world, "Steam");

        Assert.DoesNotContain(Steam + @"\steam.exe", Removable(scan), StringComparer.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("foo://uninstall")]
    [InlineData("ftp://host/x")]
    [Trait("Rule", "S-05")]
    public async Task S1_1_ForeignProgramWithoutOwnFolderAndAUriInTheCommand_KeepsTheBorrowedRoot(string uri)
    {
        // safety-1 S1-1 scenario 1: "Foo" has no InstallLocation; its exe-folder root must not be taken back.
        var world = new ScenarioWorld()
            .Program("Foo Updater", "Foo Updater", @"C:\Foo", "\"C:\\Foo\\unins.exe\"", "Foo Inc")
            .Program("Foo", "Foo", null, $"\"C:\\Foo\\foo.exe\" {uri}", "Other Vendor")
            .File(@"C:\Foo\foo.exe", @"C:\Foo\data.bin", @"C:\Foo\unins.exe");

        var scan = await ScanAsync(world, "Foo Updater");

        Assert.DoesNotContain(@"C:\Foo\foo.exe", Removable(scan), StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"C:\Foo\data.bin", Removable(scan), StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Rule", "S-05")]
    public async Task S1_1_SteamGameWithoutInstallLocationAndNoHolder_GameFilesAreNotRemovable()
    {
        // safety-1 S1-1 scenario 2: the game record has no own folder, Steam sits on D:\ and no holder protects steamapps.
        const string Library = @"D:\Steam";
        var world = new ScenarioWorld()
            .Program("Steam", "Steam", Library, $"\"{Library}\\uninstall.exe\"", "Valve Corporation")
            .Program("Steam App 100", "Some Game", null, $"\"{Library}\\steam.exe\" steam://uninstall/100", "Some Studio")
            .File(Library + @"\steam.exe", Library + @"\uninstall.exe", Library + @"\steamapps\common\Some Game\game.exe");

        var scan = await ScanAsync(world, "Steam");

        Assert.DoesNotContain(Library + @"\steamapps\common\Some Game\game.exe", Removable(scan), StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(Library + @"\steam.exe", Removable(scan), StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Rule", "S-14")]
    public async Task S09_SharedDllUsedTwice_NotPlannedForRemoval()
    {
        var scan = await ScanAsync(SharedDllWorld(2), "Discord");

        var folder = Found(scan, VendorCommon);
        Assert.Contains(folder.Contents!.Excluded, e => e.RuleCode == "S-09" && Text(e.Target).Equals(SharedDll, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(SharedDll, Removable(scan), StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Rule", "S-14")]
    public async Task S09_SharedDllCounterGrowsAfterTheSearch_RecheckRefuses()
    {
        var world = SharedDllWorld(1);
        var scan = await ScanAsync(world, "Discord");
        var folder = Found(scan, VendorCommon);
        Assert.DoesNotContain(folder.Contents!.Excluded, e => Text(e.Target).Equals(SharedDll, StringComparison.OrdinalIgnoreCase));
        var file = new FileSystemTarget(world.Normalizer.Normalize(SharedDll, PathInputKind.Literal).Value!, IsDirectory: false);
        Assert.True(Recheck(world, scan, file).IsAllowed);

        world.SharedDll(SharedDll, 2);

        var verdict = Recheck(world, scan, file);
        Assert.False(verdict.IsAllowed);
        Assert.Equal(SafetyRuleId.S09, verdict.Rule);
    }

    [Fact]
    public async Task S06_TwoProgramsWithOneFolder_FolderIsSkippedWithTheOtherName()
    {
        const string shared = @"C:\Program Files\Vendor";
        const string a = "{11111111-1111-1111-1111-111111111111}";
        const string b = "{22222222-2222-2222-2222-222222222222}";
        var world = new ScenarioWorld()
            .Program(a, "App A", shared, msi: true)
            .Program(b, "App B", shared, msi: true)
            .File(shared + @"\common.dll");

        var scan = await ScanAsync(world, "App A");

        Found(scan, $@"{Uninstall}\{a}");
        var folder = At(scan, shared);
        Assert.NotNull(folder);
        Assert.Equal(FindingGroup.Skipped, folder.Group);
        Assert.False(folder.IsSelectable);
        var other = Assert.Single(folder.SkipReason!.Programs);
        Assert.Equal("App B", other.DisplayName);
        Assert.Equal(scan.Catalog.Programs.Single(p => p.DisplayName == "App B").Id, other.Id);
        Assert.DoesNotContain(Removable(scan), t => IsUnder(t, shared));
    }

    [Fact]
    public async Task S06_ChildRecordWithTheSameFolder_IsNotAConflict()
    {
        const string shared = @"C:\Program Files\Vendor";
        var world = new ScenarioWorld()
            .Program("App A", "App A", shared)
            .Program("App A Helper", "App A Helper", shared, parentKeyName: "App A")
            .File(shared + @"\app.exe");

        var scan = await ScanAsync(world, "App A");

        Assert.Null(Found(scan, shared).SkipReason);
    }

    [Fact]
    [Trait("Rule", "S-05")]
    public async Task S19_SteamRegisteredWithShortNameAndOtherCase_GameLibraryStaysUntouched()
    {
        var world = DiscordAndSteam(@"C:\PROGRA~2\steam\");
        world.Files.AddShortName(@"C:\Program Files (x86)", "PROGRA~2");

        var scan = await ScanAsync(world, "Discord");

        AssertDiscordAndSteam(scan);
    }

    [Fact]
    public async Task S03_UninstallerProSearched_QuarantineAndOwnFoldersAreNotFound()
    {
        const string app = @"C:\Tools\Uninstaller";
        string[] own =
        [
            @"C:\$UninstallerQuarantine\op1\files\1", @"C:\ProgramData\Uninstaller\journal\2026-12.jsonl",
            @"C:\Q\Quarantine\op2\files\1", @"C:\Q\Old\op3\files\1", app + @"\Uninstaller.exe",
        ];
        var world = new ScenarioWorld()
            .Program("Uninstaller Pro", "Uninstaller Pro", app, publisher: "Uninstaller Labs", icon: @"C:\Q\Quarantine\x.exe")
            .File(own)
            .File(@"C:\Q\Quarantine\.uninstaller-quarantine", @"C:\Q\Old\.uninstaller-quarantine", @"C:\Q\Quarantine\x.exe")
            .File(Roaming + @"\Uninstaller Pro\settings.json")
            .Quarantine(@"C:\Q\Quarantine", @"C:\Q\Old", @"C:\$UninstallerQuarantine");
        world.Environment.SetKnownFolder(KnownFolder.ApplicationDirectory, app);

        var scan = await ScanAsync(world, "Uninstaller Pro");

        Found(scan, Roaming + @"\Uninstaller Pro");
        string[] protectedFolders = [@"C:\$UninstallerQuarantine", @"C:\ProgramData\Uninstaller", @"C:\Q\Quarantine", @"C:\Q\Old", app];
        foreach (var folder in protectedFolders)
        {
            Assert.DoesNotContain(Removable(scan), t => IsUnder(t, folder) || IsUnder(folder, t));
            Assert.DoesNotContain(All(scan), f => IsUnder(Text(f.Target), folder) || IsUnder(folder, Text(f.Target)));
        }
    }

    [Fact]
    [Trait("Rule", "S-07")]
    public async Task S04_ProgramOfMicrosoft_SharedKeysAndPublisherFoldersAreNotFound()
    {
        var scan = await ScanAsync(ContosoNotes(), "Contoso Notes");

        Found(scan, Local + @"\Microsoft\Contoso Notes");
        string[] shared =
        [
            Local + @"\Microsoft", @"HKCU\Software\Microsoft", @"HKCU\Software", Uninstall,
            @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run",
        ];
        Assert.DoesNotContain(All(scan), f => shared.Contains(Text(f.Target), StringComparer.OrdinalIgnoreCase));
        Assert.DoesNotContain(
            All(scan),
            f => f.Confidence > Confidence.Low && f.Evidence.All(e => e.Kind is EvidenceKind.ExactPublisherName or EvidenceKind.CommonPublisherName));
    }

    [Fact]
    public async Task S07_NameOfStopWordsOnly_FoldersNamedByThemAreNotFound()
    {
        const string install = @"C:\Program Files\Game Launcher Tools";
        var world = new ScenarioWorld()
            .Program("Game Launcher Tools", "Game Launcher Tools", install)
            .File(install + @"\glt.exe", Roaming + @"\Game\a", Roaming + @"\Launcher\a", Roaming + @"\Tools\a");

        var scan = await ScanAsync(world, "Game Launcher Tools");

        Found(scan, install);
        string[] generic = [Roaming + @"\Game", Roaming + @"\Launcher", Roaming + @"\Tools"];
        Assert.DoesNotContain(Removable(scan), t => generic.Any(g => IsUnder(t, g)));
    }

    [Theory]
    [InlineData("Microsoft Visual C++ 2015-2022 Redistributable (x64)")]
    [InlineData("Hidden Component")]
    public async Task S15_RuntimeOrSystemComponent_SearchIsNotRun(string name)
    {
        var world = new ScenarioWorld()
            .Program("vc", "Microsoft Visual C++ 2015-2022 Redistributable (x64)", publisher: "Microsoft Corporation")
            .Program("hidden", "Hidden Component", @"C:\Program Files\Hidden", systemComponent: true)
            .Program("Zorbix", "Zorbix")
            .File(@"C:\Program Files\Hidden\h.dll", Roaming + @"\Hidden Component\a", Roaming + @"\Zorbix\a");

        var scan = await ScanAsync(world, name);

        Assert.Equal(ScanStatus.NotRunSystemComponent, scan.Result.Status);
        Assert.Empty(scan.Result.Findings);
        Assert.Equal(0, world.ProviderCalls);

        // Positive control: the same world does search for an ordinary program.
        Found(await ScanAsync(world, "Zorbix"), Roaming + @"\Zorbix");
        Assert.NotEqual(0, world.ProviderCalls);
    }

    [Fact]
    [Trait("Rule", "S-14")]
    public async Task S13_DataFolderReplacedByJunctionAfterTheSearch_RecheckRefuses()
    {
        var modules = DiscordData + @"\modules";
        var world = new ScenarioWorld()
            .Program("Discord", "Discord", icon: modules + @"\helper.exe")
            .File(Discord + @"\Update.exe", modules + @"\helper.exe", @"C:\Windows\System32\kernel32.dll");
        var scan = await ScanAsync(world, "Discord");
        var finding = Found(scan, modules);

        world.Files.ReplaceWithJunction(DiscordData, @"C:\Windows");

        var verdict = Recheck(world, scan, finding.Target);
        Assert.False(verdict.IsAllowed);
        Assert.Equal(SafetyRuleId.S13, verdict.Rule);
    }

    /// <summary>BUG-P20-02 at scenario level: the folder of an exe of a program without InstallLocation, not named after it, is only a Low finding.</summary>
    [Fact]
    public async Task BugP20_02_ExecutableFolderNotNamedAfterTheProgram_FindingIsLow()
    {
        const string vendor = Local + @"\Vendor";
        var world = new ScenarioWorld()
            .Program("Discord", "Discord", icon: vendor + @"\helper.exe")
            .File(Discord + @"\Update.exe", vendor + @"\helper.exe");
        var scan = await ScanAsync(world, "Discord");

        Assert.Equal(Confidence.Low, Found(scan, vendor).Confidence);
    }


    [Fact]
    [Trait("Rule", "S-14")]
    public async Task S05_ProgramInstalledInsideAFoundFolderAfterTheSearch_RecheckRefuses()
    {
        const string vendor = Local + @"\Discord Helper"; // named after the program: its exe folder is confirmed (BUG-P20-02)
        var world = new ScenarioWorld()
            .Program("Discord", "Discord", icon: vendor + @"\helper.exe")
            .File(Discord + @"\Update.exe", vendor + @"\helper.exe");
        var scan = await ScanAsync(world, "Discord");
        var finding = Found(scan, vendor);
        Assert.Equal(Confidence.High, finding.Confidence);
        Assert.True(Recheck(world, scan, finding.Target).IsAllowed);

        world.Program("NewApp", "New App", vendor + @"\NewApp").File(vendor + @"\NewApp\new.exe");
        var (index, _) = await world.IndexAsync(scan.Targets, TestContext.Current.CancellationToken);

        var verdict = Recheck(world, scan with { Index = index }, finding.Target);
        Assert.False(verdict.IsAllowed);
        Assert.Equal(SafetyRuleId.S05, verdict.Rule);
    }

    /// <summary>F-087 AC-17, NFR-2: ten runs in a row under different cultures give the same result.</summary>
    [Fact]
    public async Task S19_TenRunsUnderDifferentCultures_SameResult()
    {
        string[] cultures = ["ru-RU", "en-US", "tr-TR"];
        var previous = CultureInfo.CurrentCulture;
        try
        {
            string? expected = null;
            for (var run = 0; run < 10; run++)
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultures[run % cultures.Length]);
                var discord = await ScanAsync(DiscordAndSteam(), "Discord");
                var steam = await ScanAsync(DiscordAndSteam(), "Steam");
                var actual = string.Join('\n', new[] { discord, steam }.SelectMany(s =>
                    All(s).Select(f => $"{Text(f.Target)}|{f.Group}|{f.Confidence}|{f.IsSelectedByDefault}|{Included(f).Count()}")));
                expected ??= actual;
                Assert.Equal(expected, actual);
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    private static void AssertDiscordAndSteam(ScenarioScan scan)
    {
        Assert.True(Found(scan, DiscordData).Confidence >= Confidence.Medium);
        Assert.True(Found(scan, Discord).Confidence >= Confidence.Medium);
        Found(scan, @"HKCU\Software\Discord");
        Assert.DoesNotContain(Removable(scan), t => IsUnder(t, Steam));
        Assert.DoesNotContain(All(scan), f => f.IsSelectable && IsUnder(Text(f.Target), Steam));
    }

    private const string LibGame = @"D:\SteamLibrary\steamapps\common\Lib Game";

    private static string SteamUninstall(int app) => $"\"{Steam}\\steam.exe\" steam://uninstall/{app}";

    private static void AssertNothingSelectableOutside(ScenarioScan scan, string folder) => Assert.DoesNotContain(
        All(scan).Where(f => f.IsSelectable).SelectMany(f => Included(f).Prepend(f.Target)).OfType<FileSystemTarget>(),
        t => !IsUnder(t.Path.Value, folder));

    private static ScenarioWorld SteamWithTwoGames()
    {
        var world = DiscordAndSteam();
        world.Environment.AddVolume(@"D:\", VolumeKind.Fixed);
        return world.Program("Steam App 200", "Lib Game", LibGame, SteamUninstall(200)).File(LibGame + @"\lib.exe");
    }

    private static ScenarioWorld BadPrograms() => new ScenarioWorld()
        .Program("Discord", "Discord", @"C:\Program Files\Discord")
        .File(@"C:\Program Files\Discord\Discord.exe");

    private static ScenarioWorld ContosoNotes() => new ScenarioWorld()
        .Program("Contoso Notes", "Contoso Notes", publisher: "Microsoft Corporation")
        .File(Local + @"\Microsoft\Contoso Notes\notes.db")
        .UserKey(@"Software\Microsoft\Contoso Notes");

    private const string VendorCommon = @"C:\Program Files\Common Files\Vendor";
    private const string SharedDll = VendorCommon + @"\shared.dll";

    /// <summary>Discord installed into the vendor folder of Common Files (only InstallLocation makes such a folder a root, F-027 FR-7).
    /// Single files are never findings of their own — a file is removed as a planned element of its folder.</summary>
    private static ScenarioWorld SharedDllWorld(uint count) => new ScenarioWorld()
        .Program("Discord", "Discord", VendorCommon)
        .File(VendorCommon + @"\Discord.exe", SharedDll)
        .SharedDll(SharedDll, count);
}
