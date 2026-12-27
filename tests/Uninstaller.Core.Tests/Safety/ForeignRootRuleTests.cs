using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Tests.Anchors;

namespace Uninstaller.Core.Tests.Safety;

/// <summary>S-05 in the guard (F-027 FR-15..FR-17): attack scenarios of the spec «Безопасность», Evaluate and Recheck alike.</summary>
public sealed class ForeignRootRuleTests
{
    private const string Steam = @"C:\Program Files (x86)\Steam";
    private const string GameX = @"C:\Program Files (x86)\Steam\steamapps\common\Game X";

    [Fact]
    public async Task S05_DiscordRpcInsideASteamGame_RejectedWithTheGameAsOwnerAndLogged()
    {
        using var world = SteamWorld();
        world.Add("discord", "Discord", $@"{AnchorWorld.Local}\Discord");
        var context = await Context(world, "discord");

        var verdict = world.Guard.Evaluate(world.File($@"{GameX}\discord-rpc.dll"), context);

        VerdictAssert.Rejected(verdict, SafetyRuleId.S05, SafetyReason.InsideForeignRoot);
        Assert.Equal(["gamex"], verdict.Programs.Select(p => p.Value));
        Assert.Equal(GameX, verdict.Subject);
        Assert.Contains(world.GuardLog.Entries, e => e.Message.Contains("S-05", StringComparison.Ordinal) && e.Message.Contains("discord-rpc.dll", StringComparison.Ordinal));
        VerdictAssert.Rejected(world.Guard.Recheck(world.File($@"{GameX}\discord-rpc.dll"), context), SafetyRuleId.S05, SafetyReason.InsideForeignRoot);
    }

    [Fact]
    public async Task S05_GameAsPrimaryTarget_ItsFileInsideSteamPasses()
    {
        using var world = SteamWorld();
        var context = await Context(world, "gamex");

        VerdictAssert.Allowed(world.Guard.Evaluate(world.File($@"{GameX}\save.dat"), context));
    }

    [Fact]
    public async Task S05_SteamAsTarget_FolderWithGameInsideRejectedFileAllowed()
    {
        using var world = SteamWorld();
        var context = await Context(world, "steam");

        var folder = world.Guard.Evaluate(world.Folder(Steam), context);

        VerdictAssert.Rejected(folder, SafetyRuleId.S05, SafetyReason.ContainsOtherProgramRoot);
        Assert.Equal(["gamex"], folder.Programs.Select(p => p.Value));
        VerdictAssert.Allowed(world.Guard.Evaluate(world.File($@"{Steam}\steam.exe"), context));
    }

    [Fact]
    public async Task S05_SteamWithAdditionalGameAndForeignModTool_OnlyOwnFilesPass()
    {
        using var world = SteamWorld();
        world.Add("modtool", "Mod Tool", $@"{GameX}\ModTool");
        var context = await Context(world, "steam", "gamex");

        var steam = world.Guard.Evaluate(world.Folder(Steam), context);
        var game = world.Guard.Evaluate(world.Folder(GameX), context);

        VerdictAssert.Rejected(steam, SafetyRuleId.S05, SafetyReason.ContainsOtherProgramRoot);
        Assert.Equivalent(new[] { "gamex", "modtool" }, steam.Programs.Select(p => p.Value));
        VerdictAssert.Rejected(game, SafetyRuleId.S05, SafetyReason.ContainsOtherProgramRoot);
        Assert.Equal(["modtool"], game.Programs.Select(p => p.Value));
        VerdictAssert.Allowed(world.Guard.Evaluate(world.File($@"{GameX}\game.exe"), context));
        VerdictAssert.Rejected(world.Guard.Evaluate(world.File($@"{GameX}\ModTool\mt.dll"), context), SafetyRuleId.S05, SafetyReason.InsideForeignRoot);
    }

    [Fact]
    public async Task S05_TargetAndForeignShareTheFolder_NotRejectedByS05()
    {
        using var world = new AnchorWorld();
        world.Add("a", "Alpha", @"C:\Program Files\Shared");
        world.Add("b", "Bravo", @"C:\Program Files\Shared");
        var context = await Context(world, "a");

        VerdictAssert.Allowed(world.Guard.Evaluate(world.File(@"C:\Program Files\Shared\x.dll"), context));
        VerdictAssert.Allowed(world.Guard.Evaluate(world.Folder(@"C:\Program Files\Shared"), context));
    }

    [Fact]
    public async Task S05_TwoTargetsBelowAnOwnerlessFolder_FolderRejected()
    {
        using var world = new AnchorWorld();
        world.Add("a", "Alpha", @"D:\Games\Alpha");
        world.Add("b", "Bravo", @"D:\Games\Bravo");
        var context = await Context(world, "a", "b");

        var verdict = world.Guard.Evaluate(world.Folder(@"D:\Games"), context);

        VerdictAssert.Rejected(verdict, SafetyRuleId.S05, SafetyReason.ContainsOtherProgramRoot);
        VerdictAssert.Allowed(world.Guard.Evaluate(world.Folder(@"D:\Games\Alpha"), context));
    }

    [Fact]
    public async Task S05_NoIndex_EverythingRejectedEvenInsideTheTargetRoot()
    {
        using var world = new AnchorWorld();
        world.Add("foo", "Foo", @"C:\Program Files\Foo");
        var noIndex = new SafetyContext();
        var target = world.File(@"C:\Program Files\Foo\foo.dll");

        VerdictAssert.Rejected(world.Guard.Evaluate(target, noIndex), SafetyRuleId.S05, SafetyReason.IndexUnavailable);
        VerdictAssert.Rejected(world.Guard.Recheck(target, noIndex), SafetyRuleId.S05, SafetyReason.IndexUnavailable);
        VerdictAssert.Allowed(world.Guard.Evaluate(target, await Context(world, "foo")));
    }

    [Fact]
    public async Task S05_ProgramInstalledAfterTheScan_RecheckWithTheFreshIndexRejects()
    {
        using var world = new AnchorWorld();
        world.Add("foo", "Foo", @"C:\Program Files\Foo");
        var targets = await world.CaptureAsync("foo");
        var scan = new SafetyContext { Index = await world.IndexAsync(targets) };
        var plugin = world.File(@"C:\Program Files\Foo\Plugins\p.dll");
        VerdictAssert.Allowed(world.Guard.Evaluate(plugin, scan));

        world.Add("new", "New App", @"C:\Program Files\Foo\Plugins");
        var fresh = new SafetyContext { Index = await world.IndexAsync(targets) };

        VerdictAssert.Rejected(world.Guard.Recheck(plugin, fresh), SafetyRuleId.S05, SafetyReason.InsideForeignRoot);
    }

    [Fact]
    public async Task S05_RegistryTargets_NotItsBusiness()
    {
        using var world = new AnchorWorld();
        world.Add("foo", "Foo");
        var key = new RegistryKeyTarget(Testing.Paths.TestPaths.Key(@"HKCU\Software\Foo"));

        VerdictAssert.Allowed(world.Guard.Evaluate(key, new SafetyContext()));
        VerdictAssert.Allowed(world.Guard.Evaluate(key, await Context(world, "foo")));
    }

    [Fact]
    public async Task AC28_AddInWithForeignExeAsIcon_OfficeFilesAndFolderRejectedRootReduced()
    {
        // Safety T-1: the exe folder lies deep inside the foreign root and the add-in has no own InstallLocation.
        const string office16 = @"C:\Program Files\Microsoft Office\root\Office16";
        using var world = new AnchorWorld();
        world.Add("m365", "Microsoft 365", @"C:\Program Files\Microsoft Office");
        world.Add("addin", "Foo Add-in", icon: $@"{office16}\EXCEL.EXE,0");
        var targets = await world.CaptureAsync("addin");
        var index = await world.IndexAsync(targets);
        var context = new SafetyContext { Index = index };

        var mso = world.Guard.Evaluate(world.File($@"{office16}\mso.dll"), context);
        var folder = world.Guard.Evaluate(world.Folder(office16), context);

        VerdictAssert.Rejected(mso, SafetyRuleId.S05, SafetyReason.InsideForeignRoot);
        Assert.Equal(["m365"], mso.Programs.Select(p => p.Value));
        VerdictAssert.Rejected(folder, SafetyRuleId.S05, SafetyReason.InsideForeignRoot);
        var root = Assert.Single(index.GetTargetRoots(targets.Primary), r => r.Root.Path.Value == office16);
        Assert.Equal(RootTrust.Reduced, root.Trust);
    }

    [Fact]
    public async Task AC28_SteamGameUninstalledBySteamExe_SteamRejectedOwnGameFolderAllowed()
    {
        // Safety T-2: the exe folder equals the foreign root; the game's own InstallLocation does not contain steam.exe.
        const string game = @"C:\Program Files (x86)\Steam\steamapps\common\Game";
        using var world = new AnchorWorld();
        world.Add("steam", "Steam", Steam);
        world.Add("game", "Game", game, uninstall: $"\"{Steam}\\steam.exe\" steam://uninstall/480");
        var targets = await world.CaptureAsync("game");
        var index = await world.IndexAsync(targets);
        var context = new SafetyContext { Index = index };

        var exe = world.Guard.Evaluate(world.File($@"{Steam}\steam.exe"), context);

        VerdictAssert.Rejected(exe, SafetyRuleId.S05, SafetyReason.InsideForeignRoot);
        Assert.Equal(["steam"], exe.Programs.Select(p => p.Value));
        VerdictAssert.Rejected(world.Guard.Evaluate(world.Folder(Steam), context), SafetyRuleId.S05);
        VerdictAssert.Allowed(world.Guard.Evaluate(world.File($@"{game}\game.dll"), context));
        Assert.DoesNotContain(index.GetTargetRoots(targets.Primary), r => r.Root.Path.Value == Steam); // the launcher is not the game's
    }

    [Fact]
    public async Task S05_ForeignWithRegSzPercentPaths_StillOwnsItsFolder()
    {
        // Safety T-3: the REG_SZ "%" refusal (S-19) applies to targets only; a foreign program keeps its roots.
        using var world = new AnchorWorld();
        world.Add("discord", "Discord", $@"{AnchorWorld.Local}\Discord");
        world.Add("bar", "Bar", @"%ProgramFiles%\Bar", uninstall: "\"%ProgramFiles%\\Bar\\unins000.exe\"");
        var context = await Context(world, "discord");

        var verdict = world.Guard.Evaluate(world.File(@"C:\Program Files\Bar\x.dll"), context);

        VerdictAssert.Rejected(verdict, SafetyRuleId.S05, SafetyReason.InsideForeignRoot);
        Assert.Equal(["bar"], verdict.Programs.Select(p => p.Value));
    }

    [Fact]
    public async Task S05_EvaluateContainer_ContainedRootsLiftedInsideForeignAndS03StillRejected()
    {
        using var world = SteamWorld();
        world.Add("discord", "Discord", $@"{AnchorWorld.Local}\Discord");
        var steam = await Context(world, "steam");
        var discord = await Context(world, "discord");

        VerdictAssert.Allowed(world.Guard.EvaluateContainer(world.Folder(Steam), steam));
        VerdictAssert.Rejected(world.Guard.Evaluate(world.Folder(Steam), steam), SafetyRuleId.S05, SafetyReason.ContainsOtherProgramRoot);
        VerdictAssert.Rejected(world.Guard.EvaluateContainer(world.Folder($@"{GameX}\data"), discord), SafetyRuleId.S05, SafetyReason.InsideForeignRoot);
        VerdictAssert.Rejected(world.Guard.EvaluateContainer(world.Folder(@"C:\Program Files (x86)"), steam), SafetyRuleId.S03);
    }

    private static AnchorWorld SteamWorld()
    {
        var world = new AnchorWorld();
        world.Add("steam", "Steam", Steam);
        world.Add("gamex", "Game X", GameX);
        return world;
    }

    private static async Task<SafetyContext> Context(AnchorWorld world, string primary, params string[] additional) =>
        new() { Index = await world.IndexAsync(await world.CaptureAsync(primary, additional)) };
}
