using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Anchors;

/// <summary>A shared folder of an anti-cheat: a known folder + a relative path (F-070 FR-1).</summary>
public sealed record AntiCheatFolder(KnownFolder Base, string Relative);

/// <summary>
/// One anti-cheat of the catalog (F-070 FR-1). <see cref="Markers"/> are file NAMES that a game keeps in its own folder when it uses the
/// anti-cheat; <see cref="Folders"/> are its shared folders; <see cref="Services"/> and <see cref="Drivers"/> are system names of its
/// Win32 services and kernel drivers. <see cref="LabelId"/> links the entry to the F-067 "anti-cheat" label (an installed anti-cheat program).
/// </summary>
public sealed record AntiCheatEntry(
    string Id,
    string LabelId,
    IReadOnlyList<string> Markers,
    IReadOnlyList<string> MarkerFolders,
    IReadOnlyList<AntiCheatFolder> Folders,
    IReadOnlyList<string> Services,
    IReadOnlyList<string> Drivers);

/// <summary>
/// F-070 FR-1 (S-02): the ONLY anti-cheats, folders, services and drivers that are looked at. Data, extendable without a change of logic.
/// Entries without a shared folder produce no findings (a service / driver is shown only when its image lies in a shared folder); they are
/// kept so that the data can be extended. Names marked "verify in Sandbox" follow the manufacturers' installers and must be re-checked there.
/// </summary>
public static class AntiCheatCatalog
{
    public static IReadOnlyList<AntiCheatEntry> All { get; } =
    [
        // Easy Anti-Cheat, classic: %ProgramFiles(x86)%\EasyAntiCheat + service "EasyAntiCheat" (verify in Sandbox).
        new("eac", "eac", ["EasyAntiCheat_Setup.exe"], ["EasyAntiCheat"], [new(KnownFolder.ProgramFilesX86, "EasyAntiCheat")], ["EasyAntiCheat"], []),

        // Easy Anti-Cheat on the Epic Online Services: %ProgramFiles(x86)%\EasyAntiCheat_EOS + service "EasyAntiCheat_EOS" (verify in Sandbox).
        new("eac-eos", "eac", ["EasyAntiCheat_EOS_Setup.exe"], ["EasyAntiCheat"], [new(KnownFolder.ProgramFilesX86, "EasyAntiCheat_EOS")], ["EasyAntiCheat_EOS"], []),

        // BattlEye: %ProgramFiles(x86)%\Common Files\BattlEye, service "BEService", driver "BEDaisy" (verify in Sandbox: BEDaisy.sys location).
        new("battleye", "battleye", ["BEService.exe", "BEService_x64.exe"], ["BattlEye"], [new(KnownFolder.CommonProgramFilesX86, "BattlEye")], ["BEService"], ["BEDaisy"]),

        // XIGNCODE3: the driver "xhunter1" lives in the game folder / drivers folder — no shared folder (verify in Sandbox).
        new("xigncode3", "xigncode", ["xhunter1.sys", "x3.xem"], [], [], [], ["xhunter1"]),

        // nProtect GameGuard: files in the system folders (S-03); service "npggsvc" (verify in Sandbox).
        new("gameguard", "gameguard", ["GameGuard.des", "GameMon.des"], [], [], ["npggsvc"], []),

        // PunkBuster: services "PnkBstrA" / "PnkBstrB" run from SysWOW64 / System32 (S-03) (verify in Sandbox).
        new("punkbuster", "punkbuster", ["PnkBstrA.exe", "PnkBstrB.exe"], [], [], ["PnkBstrA", "PnkBstrB"], []),
    ];

    public static AntiCheatEntry? Find(string id) =>
        All.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.Ordinal));

    /// <summary>The shared folders of the entry on THIS machine, normalized (an unknown known folder or a bad path is skipped).</summary>
    public static IReadOnlyList<NormalizedPath> ResolveFolders(AntiCheatEntry entry, ISystemEnvironment environment, PathNormalizer normalizer)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var result = new List<NormalizedPath>();
        foreach (var folder in entry.Folders)
        {
            if (environment.GetKnownFolder(folder.Base) is not { } baseFolder)
            {
                continue;
            }

            var path = normalizer.Normalize($@"{baseFolder.TrimEnd('\\')}\{folder.Relative}", PathInputKind.Literal);
            if (path.IsSuccess && !result.Contains(path.Value))
            {
                result.Add(path.Value);
            }
        }

        return result;
    }
}
