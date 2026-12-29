using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Tests.Scanning;

/// <summary>P-93 item 2: Steam leaves an empty "Steam App N" key, the launcher source then reports game N without a folder. It is the
/// removed game itself, not another program. Fakes only (S-17).</summary>
public sealed class SteamEmptyUninstallKeyTests
{
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string Game = @"D:\SteamLibrary\steamapps\common\Soundpad";
    private const string Target = "reg:HKLM:64:Steam App 629520";

    private static void Legacy(ScanWorld w, string id) => w.Anchors.Add($"game:steam:{id}", $"Steam App {id}",
        configure: d => d with { LauncherId = "steam", LauncherGameId = id, LauncherRole = LauncherRole.Game, KeyName = null });

    private static async Task<Finding?> ScanOwnKeyAsync(ScanWorld w, string legacyId)
    {
        w.Anchors.System.FileSystem.AddFile(Game + @"\Soundpad.exe", [1]);
        w.Anchors.System.Registry.AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, Uninstall + @"\Steam App 629520");
        w.Anchors.Add(Target, "Soundpad", Game, publisher: "Leppsoft", keys: [$@"HKLM\{Uninstall}\Steam App 629520"]);
        var targets = await w.CaptureAsync(Target);
        w.Anchors.Remove(Target);
        Legacy(w, legacyId);
        var result = await w.ScanAsync(targets, w.RegistryProvider);
        return ScanWorld.At(result, $@"HKLM\{Uninstall}\Steam App 629520");
    }

    [Fact]
    public async Task OwnEmptyKey_SeenAsAGameWithoutFolder_IsStillTheTargets()
    {
        using var w = new ScanWorld();

        var key = await ScanOwnKeyAsync(w, "629520");

        Assert.NotNull(key);
        Assert.Null(key.SkipReason);
    }

    [Fact]
    public async Task AnotherGamesLegacyEntry_StaysForeign()
    {
        using var w = new ScanWorld();
        w.Anchors.Add(Target, "Soundpad", Game, keys: [$@"HKLM\{Uninstall}\Steam App 629520"]);
        var targets = await w.CaptureAsync(Target);
        Legacy(w, "730");

        var index = await w.Anchors.IndexAsync(targets);

        Assert.Contains(index.Foreign, p => p.Id.Value == "game:steam:730");
    }
}
