using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Launchers;
using Uninstaller.Core.Launchers.Ubisoft;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Tests.Anchors;
using Uninstaller.Core.Tests.Safety;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Launchers.Ubisoft;

/// <summary>F-065 FR-1…FR-4 (Ubisoft Connect) on the real catalog, anchors, index and guard over fakes (S-17: nothing is started for real).</summary>
public sealed class UbisoftTests
{
    private const string Launcher = @"C:\Program Files (x86)\Ubisoft\Ubisoft Game Launcher";
    private const string Installs = @"SOFTWARE\Ubisoft\Launcher\Installs";
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static LauncherWorld NewWorld()
    {
        var world = new LauncherWorld(w => [new UbisoftProvider(w.System.Registry, w.System.FileSystem, w.System.Environment, new ListLogger<UbisoftProvider>())]);
        world.Files.AddFile(Launcher + @"\UbisoftConnect.exe").AddFile(Launcher + @"\Uninstall.exe");
        world.World.System.Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Ubisoft\Launcher", "InstallDir", RegistryValue.String(Launcher + "/"));
        return world;
    }

    private static void AddInstall(LauncherWorld world, string id, string dir)
    {
        var registry = world.World.System.Registry;
        registry.AddKey(RegistryHive.LocalMachine, RegistryView.Registry32, $@"{Installs}\{id}");
        registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry32, $@"{Installs}\{id}", "InstallDir", RegistryValue.String(dir));
    }

    private static UninstallKeyBuilder Entry(LauncherWorld world, string key) => UninstallKeyBuilder.Machine32(world.World.System.Registry, key);

    private static InstalledProgram Merged(CatalogSnapshot snapshot, string id) => snapshot.Programs.Single(p => p.Data.LauncherGameId == id);

    private static async Task<SafetyContext> Context(LauncherWorld world, string primary) =>
        new() { Index = await world.World.IndexAsync(await world.World.CaptureAsync(primary)) };

    private static string Uninstall(string id) => $"\"{Launcher}\\Uninstall.exe\" -uninstall {id}";

    [Fact]
    public async Task AC1_AC2_AC3_TwoInstalls_TitlesFromUninstallOrFolder_MergedOnlyByTheKey_SlashesNormalized()
    {
        using var world = NewWorld();
        world.Files.AddDirectory(@"C:\Games\Ubisoft\Foo").AddDirectory(@"C:\Games\Ubisoft\Bar");
        AddInstall(world, "3539", "C:/Games/Ubisoft/Foo/");
        AddInstall(world, "77", "C:/Games/Ubisoft/Bar/");
        Entry(world, "Uplay Install 3539").Program("Foo Deluxe", Uninstall("3539"));
        Entry(world, "Uplay Install 1").Program("Bar", Uninstall("1")); // a similar title, another key: never merged with game 77

        var snapshot = await world.LoadAsync();

        var foo = Merged(snapshot, "3539");
        Assert.Equal("Foo Deluxe", foo.DisplayName);
        Assert.Single(snapshot.Programs, p => p.DisplayName == "Foo Deluxe"); // AC-1: the Uninstall entry is absorbed, no second row
        Assert.Equal(@"C:\Games\Ubisoft\Foo", foo.Data.InstallLocation?.Value);
        Assert.True(foo.Traits.HasFlag(ProgramTraits.Game));
        Assert.Equal("ubisoft", foo.Data.LauncherId);
        Assert.Equal("Bar", Merged(snapshot, "77").DisplayName); // from the folder name
        Assert.Equal(2, snapshot.Programs.Count(p => p.Data.LauncherRole == LauncherRole.Game));
        Assert.Single(snapshot.Programs, p => p.Id.Value.EndsWith("Uplay Install 1", StringComparison.Ordinal)); // its own row, not a game
    }

    [Fact]
    public async Task AC2_WideFolders_GameHasNoFolder()
    {
        using var world = NewWorld();
        AddInstall(world, "1", @"C:\");
        AddInstall(world, "2", @"C:\Program Files");

        var snapshot = await world.LoadAsync();

        var games = snapshot.Programs.Where(p => p.Data.LauncherRole == LauncherRole.Game).ToList();
        Assert.Equal(["Program Files", "Ubisoft 1"], games.Select(p => p.DisplayName).Order());
        Assert.All(games, p => Assert.Null(p.Data.InstallLocation));
    }

    private async Task<(NativeResult Result, CountingStarter Starter)> RunRemoval(LauncherWorld world, string id)
    {
        var program = Merged(await world.LoadAsync(), id);
        var starter = new CountingStarter();
        var time = TestClock.Create();
        var method = new LauncherUninstallMethod(world.Hub, world.Files, starter, new MemoryJournal(), time, new ListLogger<LauncherUninstallMethod>(), Substitute.For<INativeUninstallMethod>());
        return (await method.RunAsync(program, null, _ct), starter);
    }

    [Fact]
    public async Task AC4_CommandFromTheUninstallEntry_RemovedWhenTheInstallRecordVanishes_NotWhenTheProcessExits()
    {
        var system = FakeSystem.CreateDefault("alice"); // its own fake: the record is really deleted here
        system.FileSystem.AddFile(Launcher + @"\UbisoftConnect.exe").AddFile(Launcher + @"\Uninstall.exe").AddDirectory(@"C:\Games\Ubisoft\Foo");
        system.Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Ubisoft\Launcher", "InstallDir", RegistryValue.String(Launcher));
        system.Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry32, Installs + @"\3539", "InstallDir", RegistryValue.String(@"C:\Games\Ubisoft\Foo"));
        UninstallKeyBuilder.Machine32(system.Registry, "Uplay Install 3539").Program("Foo", Uninstall("3539"));
        var provider = new UbisoftProvider(system.Registry, system.FileSystem, system.Environment, new ListLogger<UbisoftProvider>());
        var hub = new LauncherHub([provider]);
        hub.Update(UbisoftProvider.LauncherId, await provider.ScanAsync(_ct));
        var starter = new CountingStarter();
        var time = new SteppedClock();
        var method = new LauncherUninstallMethod(hub, system.FileSystem, starter, new MemoryJournal(), time, new ListLogger<LauncherUninstallMethod>(), Substitute.For<INativeUninstallMethod>());
        var data = new ProgramData { DisplayName = "Foo", LauncherId = "ubisoft", LauncherGameId = "3539", LauncherRole = LauncherRole.Game };
        var program = new InstalledProgram(ProgramIds.Game("ubisoft", "3539"), "Foo", "launcher:ubisoft", data, [], ProgramTraits.Game, InstallPathState.NoPaths);

        var run = method.RunAsync(program, null, _ct);
        await time.DriveAsync(run, second =>
        {
            if (second == 8) // the launcher process "exited" long ago (it is never tracked); the record vanishes only now
            {
                    system.Registry.DeleteKeyTree(RegistryHive.LocalMachine, RegistryView.Registry32, Installs + @"\3539");
            }
        }, _ct);

        var result = await run;

        Assert.Equal(NativeOutcome.Removed, result.Outcome);
        Assert.True(result.Elapsed >= TimeSpan.FromSeconds(8));
        Assert.Equal([(Launcher + @"\Uninstall.exe", "-uninstall 3539")], starter.Started);
    }

    [Theory]
    [InlineData("\"C:\\Program Files (x86)\\Ubisoft\\Ubisoft Game Launcher\\Uninstall.bat\" -uninstall 3539")] // not an exe
    [InlineData("\"C:\\Program Files (x86)\\Ubisoft\\Ubisoft Game Launcher\\Missing.exe\" -uninstall 3539")] // no such file
    [InlineData("Uninstall.exe -uninstall 3539")] // current-folder lookup
    [InlineData("\"C:\\Program Files (x86)\\Ubisoft\\Ubisoft Game Launcher\\Uninstall.exe\" -uninstall 3539 & calc")] // not plain text
    [InlineData("\"C:\\Program Files (x86)\\Ubisoft\\Ubisoft Game Launcher\\Uninstall.exe\" -uninstall")] // not about this game
    [InlineData("\"C:\\Program Files (x86)\\Ubisoft\\Ubisoft Game Launcher\\Uninstall.exe\" -uninstall 3539 -uninstall 1234")] // S1-1: two games
    public async Task AC5_RefusedCommand_NotFound_NothingStarted(string command)
    {
        using var world = NewWorld();
        world.Files.AddDirectory(@"C:\Games\Ubisoft\Foo").AddFile(Launcher + @"\Uninstall.bat");
        AddInstall(world, "3539", @"C:\Games\Ubisoft\Foo");
        Entry(world, "Uplay Install 3539").Program("Foo", command);

        var (result, starter) = await RunRemoval(world, "3539");

        Assert.Equal(NativeOutcome.NotFound, result.Outcome);
        Assert.Equal(NativeReason.NoLauncherMethod, result.Reason);
        Assert.Empty(starter.Started);
    }

    [Fact]
    public async Task AC5_NoUninstallEntry_ManualMode()
    {
        using var world = NewWorld();
        world.Files.AddDirectory(@"C:\Games\Ubisoft\Foo");
        AddInstall(world, "3539", @"C:\Games\Ubisoft\Foo");
        var program = Merged(await world.LoadAsync(), "3539");
        var method = new LauncherUninstallMethod(world.Hub, world.Files, new CountingStarter(), new MemoryJournal(), TestClock.Create(), new ListLogger<LauncherUninstallMethod>());

        Assert.Equal(LauncherRemovalKind.Manual, method.RemovalKindOf(program));
    }

    [Fact]
    public async Task AC9_DiscordRemoval_FileInAUbisoftGameFolder_IsNotACandidate_OtherGameIsNotEither()
    {
        using var world = NewWorld();
        world.Files.AddDirectory(@"C:\Games\Ubisoft\Foo").AddDirectory(@"C:\Games\Ubisoft\Baz");
        AddInstall(world, "1", @"C:\Games\Ubisoft\Foo");
        AddInstall(world, "2", @"C:\Games\Ubisoft\Baz");
        world.Registry("Discord").Program("Discord").Text("InstallLocation", $@"{AnchorWorld.Local}\Discord");
        await world.LoadAsync();

        var discord = await Context(world, "reg:HKLM:64:Discord");
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"C:\Games\Ubisoft\Foo\discord-rpc.dll"), discord), SafetyRuleId.S05, SafetyReason.InsideForeignRoot);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(world.World.System.Environment.GetKnownFolder(KnownFolder.LocalAppData) + @"\Ubisoft Game Launcher\cache.dat"), discord), SafetyRuleId.S05);

        var game = await Context(world, "game:ubisoft:1");
        Assert.True(world.World.Guard.Evaluate(world.World.File(@"C:\Games\Ubisoft\Foo\save.dat"), game).IsAllowed);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"C:\Games\Ubisoft\Baz\b.dat"), game), SafetyRuleId.S05);
    }

    [Fact]
    public async Task Presence_IsTheInstallRecord_UnknownIdAfterACompleteScanIsAbsent()
    {
        using var world = NewWorld();
        AddInstall(world, "1", @"C:\Games\Ubisoft\Foo");
        var provider = (UbisoftProvider)world.Providers[0];

        await provider.ScanAsync(_ct);

        Assert.True(await provider.IsPresentAsync("1", _ct));
        Assert.False(await provider.IsPresentAsync("999", _ct));
    }

    [Fact]
    public async Task S1_1_ShortIdAndALongerNumberInTheCommand_NoMethod_NothingStarted()
    {
        using var world = NewWorld();
        world.Files.AddDirectory(@"C:\Games\Ubisoft\Foo");
        AddInstall(world, "46", @"C:\Games\Ubisoft\Foo");
        Entry(world, "Uplay Install 46").Program("Foo", $"\"{Launcher}\\Uninstall.exe\" uplay://uninstall/4635");

        var (result, starter) = await RunRemoval(world, "46");

        Assert.Equal((NativeOutcome.NotFound, NativeReason.NoLauncherMethod), (result.Outcome, result.Reason));
        Assert.Empty(starter.Started);
    }

    [Fact]
    public async Task S1_2_RecordWithAnInvalidName_IsNotAGame_ItsFolderStaysProtected()
    {
        using var world = NewWorld();
        world.Files.AddDirectory(@"D:\Stray");
        var registry = world.World.System.Registry;
        registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry32, Installs + @"\old-game", "InstallDir", RegistryValue.String(@"D:\Stray\"));
        world.Registry("Discord").Program("Discord").Text("InstallLocation", $@"{AnchorWorld.Local}\Discord");

        var snapshot = await world.LoadAsync();
        var discord = await Context(world, "reg:HKLM:64:Discord");

        Assert.DoesNotContain(snapshot.Programs, p => p.Data.LauncherRole == LauncherRole.Game);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"D:\Stray\discord-rpc.dll"), discord), SafetyRuleId.S05);
    }
}
