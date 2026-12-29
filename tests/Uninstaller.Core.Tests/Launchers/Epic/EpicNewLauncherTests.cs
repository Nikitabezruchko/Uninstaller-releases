using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Launchers;
using Uninstaller.Core.Launchers.Epic;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Tests.Anchors;
using Uninstaller.Core.Tests.Safety;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Launchers.Epic.EpicNewLauncherFixture;

namespace Uninstaller.Core.Tests.Launchers.Epic;

/// <summary>F-064, P-98: the new Epic Games Launcher (S-17: fakes only).</summary>
public sealed class EpicNewLauncherTests
{
    private static readonly Game Zorb = new("Zorb", @"D:\Zorbix");
    private static readonly Game Quux = new("Quux", @"D:\Games\Quux");

    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static LauncherWorld NewWorld()
    {
        var world = new LauncherWorld(w => [EpicFixture.Provider(w.System)]);
        Install(world.World.System);
        return world;
    }

    private static EpicProvider Provider(LauncherWorld world) => (EpicProvider)world.Providers[0];

    private static InstalledProgram? Row(CatalogSnapshot snapshot, string gameId) =>
        snapshot.Programs.SingleOrDefault(p => p.Data.LauncherGameId == gameId);

    private static void Installed(LauncherWorld world, params Game[] games)
    {
        WriteJournal(world.World.System, games);
        WriteCatalog(world.World.System, [.. games.DistinctBy(g => g.Name).Select(g => (g.Name, g.Name + " Game", "games", (string?)null))]);
        foreach (var game in games)
        {
            AddFiles(world.World.System, game);
        }
    }

    private static async Task<SafetyContext> Context(LauncherWorld world, string primary) =>
        new() { Index = await world.World.IndexAsync(await world.World.CaptureAsync(primary)) };

    private static async Task<SafetyContext> OtherProgram(LauncherWorld world)
    {
        world.Registry("Plonk").Program("Plonk").Text("InstallLocation", $@"{AnchorWorld.Local}\Plonk");
        await world.LoadAsync();
        return await Context(world, "reg:HKLM:64:Plonk");
    }

    [Fact]
    public async Task NewLauncher_GameWithItsEntry_OneRow_EpicsOwnCommand_SizeAndTitle()
    {
        using var world = NewWorld();
        Installed(world, Zorb);
        world.World.System.FileSystem.AddFile(Summaries + @"\" + Zorb.Iid + ".json", """{"installSize":5000}""");
        AddEntry(world.World.System, Zorb, "Zorbix");
        world.World.System.FileSystem.AddFile(Data + @"\cache\disk-size-cache.json",
            """{"entries":[{"app_id":{"appName":"Zorb"},"bytes":4000.0}]}""");

        var snapshot = await world.LoadAsync();

        var row = Row(snapshot, "Zorb")!;
        Assert.Equal(("reg:HKCU:64:EpicGames-Zorb", "epic", LauncherRole.Game), (row.Id.Value, row.Data.LauncherId, row.Data.LauncherRole));
        Assert.Single(snapshot.Programs, p => p.DisplayName == "Zorbix");
        Assert.Equal(@"D:\Zorbix", row.Data.InstallLocation!.Value.Value);
        Assert.Equal(LauncherRemovalKind.NativeUninstaller, world.Hub.FindGame("epic", "Zorb")!.Removal!.Kind);
        var game = world.Hub.LastScan("epic")!.Games!.Single();
        Assert.Equal(("Zorb Game", 4000L), (game.DisplayName, game.SizeBytes));
    }

    [Fact]
    public async Task NewLauncher_GameWithoutEntry_Manual_DataFoldersProtected()
    {
        using var world = NewWorld();
        Installed(world, Zorb);

        var snapshot = await world.LoadAsync();

        Assert.Equal("game:epic:Zorb", Row(snapshot, "Zorb")!.Id.Value);
        Assert.Equal(LauncherRemovalKind.Manual, world.Hub.FindGame("epic", "Zorb")!.Removal!.Kind);
        Assert.Equal(Exe, world.Hub.LastScan("epic")!.Executable);
        Assert.Contains(Data, Provider(world).DefaultRoots);
        var context = await OtherProgram(world);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(JournalFile), context), SafetyRuleId.S05);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(Zorb.Dir + @"\play.exe"), context), SafetyRuleId.S05);
    }

    [Fact]
    public async Task NewLauncher_GameIsTheTarget_OwnFileAllowed_NoProgramDataIsACompleteScan()
    {
        using var world = NewWorld();
        Installed(world, Zorb, Quux);
        await world.LoadAsync();
        var context = await Context(world, "game:epic:Zorb");

        Assert.True(world.World.Guard.Evaluate(world.World.File(Zorb.Dir + @"\play.exe"), context).IsAllowed);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(Quux.Dir + @"\play.exe"), context), SafetyRuleId.S05);
        Assert.False(await Provider(world).IsPresentAsync("NeverSeen", _ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewLauncher_LastLineWins(bool lastIsComplete)
    {
        using var world = NewWorld();
        var earlier = Zorb with { Complete = !lastIsComplete };
        var last = Zorb with { Complete = lastIsComplete };
        Installed(world, earlier, last);

        var snapshot = await world.LoadAsync();

        Assert.Equal(lastIsComplete, Row(snapshot, "Zorb") is not null);
        Assert.True(await Provider(world).IsPresentAsync("Zorb", _ct));
        if (!lastIsComplete)
        {
            var context = await OtherProgram(world);
            VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(Zorb.Dir + @"\play.exe"), context), SafetyRuleId.S05);
        }
    }

    [Theory]
    [InlineData("torn")]
    [InlineData("missing")]
    [InlineData("denied")]
    [InlineData("version")]
    [InlineData("short")]
    public async Task NewLauncher_JournalNotFullyUnderstood_NoRights_GameStillPresent(string damage)
    {
        using var world = NewWorld();
        var system = world.World.System;
        Installed(world, Zorb);
        await world.LoadAsync();
        switch (damage)
        {
            case "torn":
                WriteLines(system, Zorb.Line(), """{"installationId":"1AZorb","compl""");
                break;
            case "missing":
                system.FileSystem.RemoveByAnotherProcess(JournalFile);
                break;
            case "denied":
                system.FileSystem.DenyAccess(JournalFile);
                break;
            case "version":
                WriteRaw(system, "{\"version\":2,\"entries\":1}\n" + Zorb.Line() + "\n");
                break;
            default:
                WriteRaw(system, "{\"version\":1,\"entries\":5}\n" + Zorb.Line() + "\n");
                break;
        }

        system.FileSystem.RemoveByAnotherProcess(Zorb.Marker);
        Assert.True(await Provider(world).IsPresentAsync("Zorb", _ct));
        var snapshot = await world.LoadAsync();

        Assert.Null(Row(snapshot, "Zorb"));
        Assert.True(await Provider(world).IsPresentAsync("Zorb", _ct));
        Assert.True(await Provider(world).IsPresentAsync("NeverSeen", _ct));
        await OtherProgram(world);
        world.World.Remove("game:epic:Zorb"); // only the launcher roots may protect
        AssertProtected(world, await Context(world, "reg:HKLM:64:Plonk"), Zorb.Dir + @"\play.exe");
    }

    [Theory]
    [InlineData(@"Games\Rel")]
    [InlineData(@"D:\Games\..\Rel")]
    [InlineData(@"D:\")]
    [InlineData(@"C:\Program Files")]
    [InlineData(Folder)]
    [InlineData(Folder + @"\Sub")]
    [InlineData(Local)]
    [InlineData(Local + @"\Epic Games")]
    [InlineData(Data + @"\x")]
    public async Task NewLauncher_UnsafeDir_GivesNoFolder(string dir)
    {
        using var world = NewWorld();
        var game = new Game("Bad", dir);
        WriteJournal(world.World.System, game);
        WriteCatalog(world.World.System, ("Bad", "Bad Game", "games", null));
        if (dir.Contains(':') && !dir.Contains(".."))
        {
            world.Files.AddFile(dir.TrimEnd('\\') + @"\.egstore\" + game.Iid + ".manifest");
        }

        var snapshot = await world.LoadAsync();

        Assert.Null(Row(snapshot, "Bad")?.Data.InstallLocation);
    }

    [Fact]
    public async Task NewLauncher_FolderWithoutProofOfTheInstall_GivesNoFolder()
    {
        using var world = NewWorld();
        Installed(world, Zorb);
        world.Files.RemoveByAnotherProcess(Zorb.Marker);

        var snapshot = await world.LoadAsync();

        Assert.Null(Row(snapshot, "Zorb")?.Data.InstallLocation);
        var context = await OtherProgram(world);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(Zorb.Dir + @"\play.exe"), context), SafetyRuleId.S05);
    }

    [Fact]
    public async Task NewLauncher_SharedAndNestedFolders_GiveNoFolderToEither()
    {
        using var world = NewWorld();
        Installed(world, new Game("Outer", @"D:\Games"), Quux);

        var snapshot = await world.LoadAsync();

        Assert.Null(Row(snapshot, "Outer")?.Data.InstallLocation);
        Assert.Null(Row(snapshot, "Quux")?.Data.InstallLocation);
    }

    [Fact]
    public async Task NewLauncher_DlcInTheGamesFolder_IsNotShown_TheGameKeepsItsFolder()
    {
        using var world = NewWorld();
        var extra = new Game("Extra", Zorb.Dir);
        WriteJournal(world.World.System, Zorb, extra);
        WriteCatalog(world.World.System, ("Zorb", "Zorbix", "games", null), ("Extra", "Zorbix Extra", "addons", "itemZorb"));
        AddFiles(world.World.System, Zorb);
        AddFiles(world.World.System, extra);

        var snapshot = await world.LoadAsync();

        Assert.Null(Row(snapshot, "Extra"));
        Assert.Equal(Zorb.Dir, Row(snapshot, "Zorb")!.Data.InstallLocation!.Value.Value);
        var context = await Context(world, "game:epic:Zorb");
        Assert.True(world.World.Guard.Evaluate(world.World.File(Zorb.Dir + @"\play.exe"), context).IsAllowed);
    }

    [Fact]
    public async Task NewLauncher_NoCatalogAndNoEntry_NotShown_EntryAloneGivesTheName()
    {
        using var world = NewWorld();
        WriteJournal(world.World.System, Zorb, Quux);
        AddFiles(world.World.System, Zorb);
        AddFiles(world.World.System, Quux);
        AddEntry(world.World.System, Quux, "Quux Quest");

        var snapshot = await world.LoadAsync();

        Assert.Null(Row(snapshot, "Zorb"));
        Assert.Equal("Quux Quest", world.Hub.FindGame("epic", "Quux")!.DisplayName);
    }

    [Fact]
    public async Task NewLauncher_EntryPointsElsewhere_NotMerged_NoFolder()
    {
        using var world = NewWorld();
        Installed(world, Zorb);
        AddEntry(world.World.System, Zorb, "Zorbix", @"D:\Other");

        var snapshot = await world.LoadAsync();

        Assert.Equal("game:epic:Zorb", Row(snapshot, "Zorb")!.Id.Value);
        Assert.Null(Row(snapshot, "Zorb")!.Data.InstallLocation);
    }

    [Fact]
    public async Task Presence_RemovedOnlyWhenTheRecordAndTheProofAreBothGone()
    {
        using var world = NewWorld();
        var system = world.World.System;
        Installed(world, Zorb, Quux);
        await world.LoadAsync();
        var provider = Provider(world);

        WriteJournal(system, Quux); // the record is gone, the files are not
        Assert.True(await provider.IsPresentAsync("Zorb", _ct));

        WriteJournal(system, Zorb, Quux); // the files are gone, the record is not
        system.FileSystem.RemoveByAnotherProcess(Zorb.Marker);
        Assert.True(await provider.IsPresentAsync("Zorb", _ct));

        WriteLines(system, Quux.Line(), """{"installationId":"1AZorb","mystery":true}""");
        Assert.True(await provider.IsPresentAsync("Zorb", _ct));

        WriteJournal(system, Quux);
        Assert.False(await provider.IsPresentAsync("Zorb", _ct));
        await world.LoadAsync(); // a rescan in the middle of the wait does not lose the answer
        Assert.False(await provider.IsPresentAsync("Zorb", _ct));
    }

    [Fact]
    public async Task OldDataWithTheNewLauncher_OnlyProtects()
    {
        using var world = NewWorld();
        Installed(world, Zorb);
        EpicFixture.AddManifest(world.World.System, "Old", "Old Game", @"D:\Legacy");
        world.Files.AddDirectory(@"D:\Legacy");

        var snapshot = await world.LoadAsync();

        Assert.Null(Row(snapshot, "Old"));
        var context = await OtherProgram(world);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"D:\Legacy\a.dat"), context), SafetyRuleId.S05);
    }

    /// <summary>The removal as the launcher writes it: the installation turned incomplete, then the record of its removal.</summary>
    private static string[] Removal(Game game, string deleted = "true") =>
        [(game with { Complete = false }).Line(), $$"""{"installationId":"{{game.Iid}}","deleted":{{deleted}},"writtenAt":"2026-01-02T00:00:00Z"}"""];

    /// <summary>The state after an uninstall: a removal record after the history, no entry, no proof, some files left behind.</summary>
    private static void Uninstall(LauncherWorld world, Game game, bool keepProof = false, bool keepKey = false)
    {
        var system = world.World.System;
        WriteLines(system, [game.Line(), .. Removal(game)]);
        if (!keepProof)
        {
            system.FileSystem.RemoveByAnotherProcess(game.Marker);
        }

        if (!keepKey)
        {
            system.Registry.RemoveKeyByAnotherProcess(RegistryHive.CurrentUser, RegistryView.Registry64,
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\EpicGames-" + game.Name);
        }
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task AfterUninstall_LeftoversAreAllowedOnlyWhenTheRemovalIsConfirmed(bool keepProof, bool keepKey, bool removed)
    {
        using var world = NewWorld();
        Installed(world, Zorb);
        AddEntry(world.World.System, Zorb, "Zorbix");
        var before = await world.LoadAsync();
        var target = await world.World.CaptureAsync(Row(before, "Zorb")!.Id.Value);

        Uninstall(world, Zorb, keepProof, keepKey);
        await world.LoadAsync();
        var context = new SafetyContext { Index = await world.World.IndexAsync(target) };

        var verdict = world.World.Guard.Evaluate(world.World.File(Zorb.Dir + @"\play.exe"), context);
        if (removed)
        {
            Assert.True(verdict.IsAllowed); // the captured target keeps its own folder
        }

        Assert.Equal(!removed, await Provider(world).IsPresentAsync("Zorb", _ct));

        // The folder stays a root of the launcher for everybody else only while the removal is not confirmed.
        world.Registry("Plonk").Program("Plonk").Text("InstallLocation", $@"{AnchorWorld.Local}\Plonk");
        await world.LoadAsync();
        world.World.Remove("reg:HKCU:64:EpicGames-Zorb");
        var other = await Context(world, "reg:HKLM:64:Plonk");
        Assert.Equal(removed, world.World.Guard.Evaluate(world.World.File(Zorb.Dir + @"\play.exe"), other).IsAllowed);
        Assert.Equal(!removed, await Provider(world).IsPresentAsync("Zorb", _ct));
    }

    [Fact]
    public async Task ManualGame_ConfirmedRemovalRecord_IsAbsent_UnavailableVolumeIsNot()
    {
        using var world = NewWorld();
        var far = new Game("Far", @"E:\Far");
        world.World.System.Environment.AddVolume(@"D:\", VolumeKind.Fixed, "NTFS");
        Installed(world, Zorb);
        await world.LoadAsync();

        Uninstall(world, Zorb);

        Assert.False(await Provider(world).IsPresentAsync("Zorb", _ct));
        await world.LoadAsync();
        Assert.False(await Provider(world).IsPresentAsync("Zorb", _ct));
        Assert.False(await Provider(world).IsPresentAsync("NeverSeen", _ct)); // the scan is complete again

        WriteLines(world.World.System, [far.Line(), .. Removal(far)]); // drive E: is not there
        await world.LoadAsync();
        Assert.True(await Provider(world).IsPresentAsync("Far", _ct));
    }

    [Theory]
    [InlineData(@"D:\Other\..\Zorbix")]
    [InlineData("relative")]
    public async Task NewLauncher_EntryWithAMalformedFolder_IsNotMerged(string location)
    {
        using var world = NewWorld();
        Installed(world, Zorb);
        AddEntry(world.World.System, Zorb, "Zorbix", location);

        var snapshot = await world.LoadAsync();

        Assert.Equal("game:epic:Zorb", Row(snapshot, "Zorb")!.Id.Value);
        Assert.Null(Row(snapshot, "Zorb")!.Data.InstallLocation);
    }

    [Fact]
    public async Task NewLauncher_NoCatalog_GameWithItsEntryIsStillAGame()
    {
        using var world = NewWorld();
        WriteJournal(world.World.System, Zorb);
        AddFiles(world.World.System, Zorb);
        AddEntry(world.World.System, Zorb, "Zorbix");

        var snapshot = await world.LoadAsync();

        Assert.Equal(LauncherRole.Game, Row(snapshot, "Zorb")!.Data.LauncherRole);
    }

    // ---- safety-1 / review-1 ----

    private const string OldExe = EpicFixture.Folder + @"\Portal\Binaries\Win64\EpicGamesLauncher.exe";

    private static void AssertProtected(LauncherWorld world, SafetyContext context, string path) =>
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(path), context), SafetyRuleId.S05);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task S1_1_EntryOfTheOldLauncher_IsNeverGivenTheFolderOfTheNewOne(bool newHasItsEntry)
    {
        using var world = NewWorld();
        world.Registry("{OLD}").Program("Epic Games Launcher", "MsiExec.exe /X{OLD}");
        if (newHasItsEntry)
        {
            UninstallKeyBuilder.User(world.World.System.Registry, "{NEW}").Program("Epic Games Launcher").Text("InstallLocation", Folder);
        }

        var snapshot = await world.LoadAsync();

        var old = snapshot.Programs.Single(p => p.Id.Value == "reg:HKLM:64:{OLD}");
        Assert.NotEqual(LauncherRole.Launcher, old.Data.LauncherRole);
        Assert.Null(old.Data.InstallLocation);
        Assert.Equal(newHasItsEntry ? "{NEW}" : null, world.Hub.LastScan("epic")!.UninstallKeyName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task S1_2_NewLauncherExeGoneForAMoment_JournalGameStaysPresent(bool journalUnreadable)
    {
        using var world = NewWorld();
        world.Files.AddFile(OldExe).AddDirectory(EpicFixture.Manifests);
        Installed(world, Zorb);
        await world.LoadAsync();

        world.Files.RemoveByAnotherProcess(Exe);
        if (journalUnreadable)
        {
            world.Files.DenyAccess(JournalFile);
        }

        await world.LoadAsync();

        Assert.True(await Provider(world).IsPresentAsync("Zorb", _ct));
        Assert.Equal(!journalUnreadable, !await Provider(world).IsPresentAsync("NeverSeen", _ct));
    }

    [Fact]
    public async Task S1_2_GameOfTheOldLauncher_StaysPresentAfterTheNewOneAppears_UntilItsManifestGoes()
    {
        using var world = new LauncherWorld(w => [EpicFixture.Provider(w.System)]);
        var system = world.World.System;
        EpicFixture.Install(system);
        EpicFixture.AddManifest(system, "Old", "Old Game", @"D:\Legacy");
        await world.LoadAsync();

        Install(system);
        WriteJournal(system);
        await world.LoadAsync();
        Assert.True(await Provider(world).IsPresentAsync("Old", _ct));

        system.FileSystem.RemoveByAnotherProcess(EpicFixture.Manifests + @"\Old.item");
        await world.LoadAsync();
        Assert.False(await Provider(world).IsPresentAsync("Old", _ct));
    }

    [Theory]
    [InlineData(@"D:\Zorbix\Legacy")]
    [InlineData(@"D:\Zorbix")]
    public async Task S1_3_FolderOfAnOldGameInsideOrSameAsTheNewOne_IsProtected(string oldFolder)
    {
        using var world = NewWorld();
        Installed(world, Zorb);
        EpicFixture.AddManifest(world.World.System, "Old", "Old Game", oldFolder);
        world.Files.AddFile(oldFolder + @"\old.exe");

        var snapshot = await world.LoadAsync();

        Assert.Null(Row(snapshot, "Zorb")!.Data.InstallLocation);
        AssertProtected(world, await OtherProgram(world), oldFolder + @"\old.exe");
    }

    [Theory]
    [InlineData(@"D:\Legacy\Zorb")]
    [InlineData(@"D:\Legacy")]
    public async Task S1_3_OldLauncherInCharge_FolderOfAJournalGameInsideOrSame_IsProtected(string journalFolder)
    {
        using var world = new LauncherWorld(w => [EpicFixture.Provider(w.System)]);
        var system = world.World.System;
        EpicFixture.Install(system);
        system.Environment.AddVolume(@"D:\", VolumeKind.Fixed, "NTFS");
        EpicFixture.AddManifest(system, "Old", "Old Game", @"D:\Legacy");
        var game = new Game("Zorb", journalFolder);
        WriteJournal(system, game);
        AddFiles(system, game);

        var snapshot = await world.LoadAsync();

        Assert.Null(Row(snapshot, "Old")!.Data.InstallLocation);
        AssertProtected(world, await OtherProgram(world), journalFolder + @"\play.exe");
    }

    [Theory]
    [InlineData(Local + @"\Epic Games\Zorb")]
    [InlineData(@"D:\Kit\Zo~rb")]
    [InlineData(Folder + @"\Zorb")]
    public async Task S1_4_FolderThatGivesNoRights_IsStillProtected_AlsoFromTheLauncherRemoval(string dir)
    {
        using var world = NewWorld();
        var game = new Game("Zorb", dir);
        Installed(world, game);
        UninstallKeyBuilder.User(world.World.System.Registry, "{NEW}").Program("Epic Games Launcher").Text("InstallLocation", Folder);

        AssertProtected(world, await OtherProgram(world), dir + @"\play.exe");
        AssertProtected(world, await Context(world, "reg:HKCU:64:{NEW}"), dir + @"\play.exe");
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("denied")]
    [InlineData("torn")]
    [InlineData("no launcher")]
    public async Task S1_5_WhatWasReadBeforeStaysProtected(string damage)
    {
        using var world = NewWorld();
        Installed(world, Zorb);
        await world.LoadAsync();
        switch (damage)
        {
            case "missing":
                world.Files.RemoveByAnotherProcess(JournalFile);
                break;
            case "denied":
                world.Files.DenyAccess(JournalFile);
                break;
            case "torn":
                WriteRaw(world.World.System, "{\"ver");
                break;
            default:
                world.Files.RemoveByAnotherProcess(Exe);
                break;
        }

        await OtherProgram(world);
        world.World.Remove("game:epic:Zorb"); // the row of the first scan: only the launcher roots may protect
        AssertProtected(world, await Context(world, "reg:HKLM:64:Plonk"), Zorb.Dir + @"\play.exe");
    }

    [Theory]
    [InlineData("false")]
    [InlineData("\"yes\"")]
    public async Task R1_1_RecordThatDoesNotSayDeleted_IsNotARemoval(string deleted)
    {
        using var world = NewWorld();
        Installed(world, Zorb);
        await world.LoadAsync();

        WriteLines(world.World.System, [Zorb.Line(), .. Removal(Zorb, deleted)]);
        world.Files.RemoveByAnotherProcess(Zorb.Marker);
        await world.LoadAsync();

        Assert.True(await Provider(world).IsPresentAsync("Zorb", _ct));
        await OtherProgram(world);
        world.World.Remove("game:epic:Zorb"); // the row of the first scan: only the launcher roots may protect
        AssertProtected(world, await Context(world, "reg:HKLM:64:Plonk"), Zorb.Dir + @"\play.exe");
    }

    [Fact]
    public async Task R1_3_Reinstalled_TheOldRemovalRecordDoesNotKeepTheScanIncomplete()
    {
        using var world = NewWorld();
        var again = Zorb with { InstallationId = "2BZorb" };
        Installed(world, again);
        AddEntry(world.World.System, again, "Zorbix");
        WriteLines(world.World.System, [Zorb.Line(), .. Removal(Zorb), again.Line()]);

        var snapshot = await world.LoadAsync();

        Assert.Equal(Zorb.Dir, Row(snapshot, "Zorb")!.Data.InstallLocation!.Value.Value);
        Assert.False(await Provider(world).IsPresentAsync("NeverSeen", _ct));
    }

    [Theory]
    [InlineData(Folder + @"\Sub")]
    [InlineData(Data + @"\x")]
    public async Task UnsafeDirInsideTheLauncherFolders_IsProtectedFromOtherPrograms(string dir)
    {
        using var world = NewWorld();
        Installed(world, new Game("Zorb", dir));

        AssertProtected(world, await OtherProgram(world), dir + @"\play.exe");
    }

    [Fact]
    public async Task OldLauncher_EntryNamingTheParentFolder_IsStillOneRow()
    {
        using var world = new LauncherWorld(w => [EpicFixture.Provider(w.System)]);
        EpicFixture.Install(world.World.System);
        world.Registry("{OLD}").Program("Epic Games Launcher").Text("InstallLocation", @"C:\Program Files (x86)\Epic Games\");

        var snapshot = await world.LoadAsync();

        var row = Assert.Single(snapshot.Programs, p => p.DisplayName == "Epic Games Launcher");
        Assert.True(row.Traits.HasFlag(ProgramTraits.Launcher));
    }

    [Fact]
    public async Task EntryWithAMalformedFolder_IsNotProbedForTheLauncher()
    {
        using var world = new LauncherWorld(w => [EpicFixture.Provider(w.System)]);
        world.Files.AddFile(@"C:\Epic\EpicGamesLauncher.exe");
        world.Registry("{BAD}").Program("Epic Games Launcher").Text("InstallLocation", @"C:\Other\..\Epic");

        await world.LoadAsync();

        Assert.False(world.Hub.LastScan("epic")!.Found);
    }

    [Fact]
    public async Task OldLauncherFromTheStart_GameAlsoInTheJournal_ManifestAloneDoesNotDecide()
    {
        using var world = new LauncherWorld(w => [EpicFixture.Provider(w.System)]);
        var system = world.World.System;
        EpicFixture.Install(system);
        system.Environment.AddVolume(@"D:\", VolumeKind.Fixed, "NTFS");
        EpicFixture.AddManifest(system, "Zorb", "Zorbix", Zorb.Dir);
        WriteJournal(system, Zorb);
        AddFiles(system, Zorb);
        await world.LoadAsync();

        system.FileSystem.RemoveByAnotherProcess(EpicFixture.Manifests + @"\Zorb.item");

        Assert.True(await Provider(world).IsPresentAsync("Zorb", _ct));
    }

    // ---- safety-2 ----

    private const string OldData = @"C:\ProgramData\Epic\EpicGamesLauncher";

    private static async Task<LauncherWorld> OldLauncherWithZorb()
    {
        var world = new LauncherWorld(w => [EpicFixture.Provider(w.System)]);
        var system = world.World.System;
        EpicFixture.Install(system);
        system.Environment.AddVolume(@"D:\", VolumeKind.Fixed, "NTFS");
        EpicFixture.AddManifest(system, "Zorb", "Zorbix", Zorb.Dir);
        AddFiles(system, Zorb);
        await world.LoadAsync();
        return world;
    }

    [Theory]
    [InlineData("in the journal", false)]
    [InlineData("torn journal", true)]
    [InlineData("not in the journal", false)]
    [InlineData("not in the journal", true)]
    [InlineData("no journal", true)]
    public async Task S2_1_MovingToTheNewLauncher_TheGameStaysPresent(string journal, bool rescan)
    {
        using var world = await OldLauncherWithZorb();
        var system = world.World.System;
        system.FileSystem.RemoveByAnotherProcess(OldData); // the old launcher's data goes with it, the game stays
        system.FileSystem.AddFile(Exe).AddDirectory(Data);
        switch (journal)
        {
            case "in the journal":
                WriteJournal(system, Zorb);
                break;
            case "torn journal":
                WriteRaw(system, "{\"ver");
                break;
            case "not in the journal":
                WriteJournal(system);
                break;
        }

        if (rescan)
        {
            await world.LoadAsync();
        }

        Assert.True(await Provider(world).IsPresentAsync("Zorb", _ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task S2_1_NewLauncherAppeared_ItemGoneButTheGameKeepsItsProof_Present(bool rescan)
    {
        using var world = await OldLauncherWithZorb();
        var system = world.World.System;
        system.FileSystem.AddFile(Exe).AddDirectory(Data);
        WriteJournal(system);
        system.FileSystem.RemoveByAnotherProcess(EpicFixture.Manifests + @"\Zorb.item");
        if (rescan)
        {
            await world.LoadAsync();
        }

        Assert.True(await Provider(world).IsPresentAsync("Zorb", _ct));

        system.FileSystem.RemoveByAnotherProcess(Zorb.Marker);
        Assert.False(await Provider(world).IsPresentAsync("Zorb", _ct));
    }

    [Fact]
    public async Task S2_1_Control_OldLauncherOnly_RemovedItemMeansAbsent()
    {
        using var world = await OldLauncherWithZorb();

        world.Files.RemoveByAnotherProcess(EpicFixture.Manifests + @"\Zorb.item");

        Assert.False(await Provider(world).IsPresentAsync("Zorb", _ct));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task S2_1_GameJudgedPresent_ItsFolderStaysProtected(bool journal, bool launcherGone)
    {
        using var world = await OldLauncherWithZorb();
        var system = world.World.System;
        system.FileSystem.RemoveByAnotherProcess(OldData);
        if (launcherGone)
        {
            system.FileSystem.RemoveByAnotherProcess(EpicFixture.Exe);
        }
        else
        {
            system.FileSystem.AddFile(Exe).AddDirectory(Data);
            if (journal)
            {
                WriteJournal(system);
            }
        }

        await OtherProgram(world);
        world.World.Remove("game:epic:Zorb"); // only the launcher roots may protect

        AssertProtected(world, await Context(world, "reg:HKLM:64:Plonk"), Zorb.Dir + @"\play.exe");
    }

    [Fact]
    public async Task S2_1_ConfirmedRemovalOfAManifestGame_LeavesTheFolderUnprotected()
    {
        using var world = await OldLauncherWithZorb();
        world.Files.RemoveByAnotherProcess(EpicFixture.Manifests + @"\Zorb.item");

        await OtherProgram(world);
        world.World.Remove("game:epic:Zorb");

        Assert.True(world.World.Guard.Evaluate(world.World.File(Zorb.Dir + @"\play.exe"), await Context(world, "reg:HKLM:64:Plonk")).IsAllowed);
    }

    [Fact]
    public async Task S2_1_NoLauncherFoundForAMoment_ItemGone_TheProofKeepsTheGamePresent()
    {
        using var world = await OldLauncherWithZorb();
        world.Files.RemoveByAnotherProcess(EpicFixture.Exe);
        world.Files.RemoveByAnotherProcess(EpicFixture.Manifests + @"\Zorb.item");

        Assert.True(await Provider(world).IsPresentAsync("Zorb", _ct));
    }

    // ---- safety-3 ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task S3_1_ManifestThereButNotReadable_TheFolderStaysProtected(bool damaged)
    {
        using var world = await OldLauncherWithZorb();
        var item = EpicFixture.Manifests + @"\Zorb.item";
        if (damaged)
        {
            world.Files.RemoveByAnotherProcess(item);
            world.Files.AddFile(item, "{ not json");
        }
        else
        {
            world.Files.DenyAccess(item);
        }

        await OtherProgram(world);
        world.World.Remove("game:epic:Zorb"); // only the launcher roots may protect

        AssertProtected(world, await Context(world, "reg:HKLM:64:Plonk"), Zorb.Dir + @"\play.exe");
    }

    [Fact]
    public async Task R3_1_GameDroppedFromTheJournalButStillOnDisk_TheFolderStaysProtected()
    {
        using var world = NewWorld();
        Installed(world, Zorb);
        await world.LoadAsync();
        WriteJournal(world.World.System);

        await OtherProgram(world);
        world.World.Remove("game:epic:Zorb");

        AssertProtected(world, await Context(world, "reg:HKLM:64:Plonk"), Zorb.Dir + @"\play.exe");
    }

    [Fact]
    public async Task S3_1_ManifestNotReadable_JournalNamesAnotherFolder_TheManifestsFolderStaysProtected()
    {
        using var world = new LauncherWorld(w => [EpicFixture.Provider(w.System)]);
        var system = world.World.System;
        EpicFixture.Install(system);
        system.Environment.AddVolume(@"D:\", VolumeKind.Fixed, "NTFS");
        EpicFixture.AddManifest(system, "Zorb", "Zorbix", @"D:\Legacy");
        world.Files.AddFile(@"D:\Legacy\a.dat");
        Install(system);
        WriteJournal(system, Zorb);
        AddFiles(system, Zorb);
        WriteCatalog(system, ("Zorb", "Zorbix", "games", null)); // the game is shown
        await world.LoadAsync();

        var item = EpicFixture.Manifests + @"\Zorb.item";
        world.Files.RemoveByAnotherProcess(item);
        world.Files.AddFile(item, "{ not json");
        await OtherProgram(world);
        Assert.Equal(Zorb.Dir, Row(world.Catalog.Current, "Zorb")!.Data.InstallLocation!.Value.Value);
        var own = await Context(world, "game:epic:Zorb");
        Assert.True(world.World.Guard.Evaluate(world.World.File(Zorb.Dir + @"\play.exe"), own).IsAllowed);
        world.World.Remove("game:epic:Zorb");

        AssertProtected(world, await Context(world, "reg:HKLM:64:Plonk"), @"D:\Legacy\a.dat");
    }
}
