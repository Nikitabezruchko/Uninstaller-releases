namespace Uninstaller.Core.Programs.Games;

/// <summary>A known launcher (F-067 FR-5): the program is it when the name equals one of <see cref="Names"/> (a trailing version is allowed)
/// AND the publisher contains one of <see cref="Publishers"/> (an entry starting with '=' must equal the whole publisher); or when one of <see cref="MainExecutables"/> lies in the root of its folder.</summary>
internal sealed record LauncherSignature(string Id, string[] Names, string[] Publishers, string[] MainExecutables);

/// <summary>A known anti-cheat (F-067 FR-6): the name starts with one of <see cref="Names"/>; <see cref="Installers"/> are files in the root of its folder.</summary>
internal sealed record AntiCheatSignature(string Id, string[] Names, string[] Installers);

/// <summary>F-067 FR-3: the lists are data (extend them here, the code does not change). Comparison everywhere is ordinal ignore case.</summary>
internal static class GameSignatures
{
    public static readonly LauncherSignature[] Launchers =
    [
        new("steam", ["Steam"], ["Valve"], ["steam.exe"]),
        new("epic", ["Epic Games Launcher"], ["Epic Games"], ["EpicGamesLauncher.exe"]),
        new("gog", ["GOG GALAXY"], ["GOG"], ["GalaxyClient.exe"]),
        new("ubisoft", ["Ubisoft Connect", "Uplay"], ["Ubisoft"], ["UbisoftConnect.exe", "upc.exe", "Uplay.exe"]),
        new("ea", ["EA app", "EA Desktop", "Origin"], ["Electronic Arts", "=EA"], ["EADesktop.exe", "Origin.exe"]),
        new("battlenet", ["Battle.net"], ["Blizzard"], ["Battle.net.exe", "Battle.net Launcher.exe"]),
        new("riot", ["Riot Client"], ["Riot Games"], ["RiotClientServices.exe"]),
        new("xbox", ["Xbox"], ["Microsoft"], ["XboxPcApp.exe"]),
    ];

    public static readonly AntiCheatSignature[] AntiCheats =
    [
        new("eac", ["Easy Anti-Cheat", "EasyAntiCheat"], ["EasyAntiCheat_Setup.exe", "EasyAntiCheat_EOS_Setup.exe"]),
        new("battleye", ["BattlEye"], ["BEService.exe", "BEService_x64.exe"]),
        new("xigncode", ["XIGNCODE3", "XIGNCODE"], ["xhunter1.sys", "x3.xem"]),
        new("gameguard", ["nProtect GameGuard", "GameGuard"], ["GameGuard.des", "GameMon.des"]),
        new("punkbuster", ["PunkBuster"], ["PnkBstrA.exe", "PnkBstrB.exe"]),
    ];

    /// <summary>Group C: SDKs of game platforms (file names anywhere in the read part of the folder).</summary>
    public static readonly string[] PlatformSdkFiles = ["steam_api.dll", "steam_api64.dll", "Galaxy64.dll", "EOSSDK-Win64-Shipping.dll"];

    public const string ShippingExeSuffix = "-Win64-Shipping.exe";

    /// <summary>The name equals a candidate, or a candidate followed by a version ("Steam 2.1"), never by another word ("Steam Tools").</summary>
    public static bool NameEquals(string? name, string[] candidates)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var text = name.Trim();
        foreach (var candidate in candidates)
        {
            if (text.Equals(candidate, StringComparison.OrdinalIgnoreCase)
                || (text.StartsWith(candidate + " ", StringComparison.OrdinalIgnoreCase) && IsVersion(text[(candidate.Length + 1)..].Trim())))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The name starts with a candidate that is not continued by a letter or digit ("BattlEye Service" yes, "BattlEyes" no).</summary>
    public static bool NameStartsWith(string? name, string[] candidates)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var text = name.Trim();
        return candidates.Any(c => text.StartsWith(c, StringComparison.OrdinalIgnoreCase) && (text.Length == c.Length || !char.IsLetterOrDigit(text[c.Length])));
    }

    private static bool IsVersion(string rest) => rest.Length > 0 && rest.All(c => char.IsDigit(c) || c is '.' or 'v' or 'V');
}
