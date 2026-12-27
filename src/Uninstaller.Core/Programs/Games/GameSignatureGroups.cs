using System.Numerics;

namespace Uninstaller.Core.Programs.Games;

/// <summary>F-067: the groups of signs A-D that a folder showed (a game shows at least two).</summary>
[Flags]
internal enum GameGroups
{
    None = 0,
    Engine = 1,
    Components = 2,
    PlatformSdk = 4,
    ConfigStore = 8,
}

/// <summary>F-067 FR-3/FR-4: how many DIFFERENT groups of signs a folder shows. Several hits in one group count once. Pure, no I/O.</summary>
internal static class GameSignatureGroups
{
    /// <param name="groupD">Called at most once: is there a GameConfigStore exe inside the folder (S-19 by segments).</param>
    public static int Count(FolderFacts facts, Func<bool> groupD) => Count(Evaluate(facts, groupD));

    /// <summary>The number of set flags of <see cref="GameGroups"/>.</summary>
    public static int Count(GameGroups groups) => BitOperations.PopCount((uint)groups);

    /// <summary>Which groups showed.</summary>
    public static GameGroups Evaluate(FolderFacts facts, Func<bool> groupD)
    {
        var files = facts.Files;
        var dirs = new HashSet<string>(facts.Directories, StringComparer.OrdinalIgnoreCase);
        var groups = GameGroups.None;
        if (IsUnity(files, dirs) || IsUnreal(files, dirs) || IsGodot(files) || IsCry(files))
        {
            groups |= GameGroups.Engine;
        }

        if (HasGameComponents(files, dirs))
        {
            groups |= GameGroups.Components;
        }

        if (files.Any(f => GameSignatures.PlatformSdkFiles.Contains(Name(f), StringComparer.OrdinalIgnoreCase)))
        {
            groups |= GameGroups.PlatformSdk;
        }

        return groups | (groupD() ? GameGroups.ConfigStore : GameGroups.None);
    }

    private static bool IsUnity(List<string> files, HashSet<string> dirs) =>
        files.Contains("UnityPlayer.dll", StringComparer.OrdinalIgnoreCase)
        || dirs.Any(d => !d.Contains('\\') && d.EndsWith("_Data", StringComparison.OrdinalIgnoreCase)
            && (dirs.Contains(d + @"\Managed") || dirs.Contains(d + @"\il2cpp_data")));

    private static bool IsUnreal(List<string> files, HashSet<string> dirs) =>
        dirs.Contains(@"Engine\Binaries")
        || files.Any(f => f.EndsWith(GameSignatures.ShippingExeSuffix, StringComparison.OrdinalIgnoreCase) && IsProjectBinaries(f));

    private static bool IsGodot(List<string> files) =>
        files.Any(f => !f.Contains('\\') && f.EndsWith(".pck", StringComparison.OrdinalIgnoreCase))
        && files.Any(f => !f.Contains('\\') && f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));

    private static bool IsCry(List<string> files) => files.Contains(@"Bin64\CrySystem.dll", StringComparer.OrdinalIgnoreCase);

    /// <summary><c>&lt;project&gt;\Binaries\Win64\&lt;name&gt;</c> exactly.</summary>
    private static bool IsProjectBinaries(string file)
    {
        var parts = file.Split('\\');
        return parts.Length == 4 && parts[1].Equals("Binaries", StringComparison.OrdinalIgnoreCase) && parts[2].Equals("Win64", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasGameComponents(List<string> files, HashSet<string> dirs)
    {
        if (dirs.Contains("_CommonRedist") || files.Any(f => Name(f).Equals("DXSETUP.exe", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // A Redist/DirectX folder with the PhysX installer.
        return files.Any(f => Name(f).StartsWith("PhysX", StringComparison.OrdinalIgnoreCase)
            && (f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
            && f.Split('\\')[..^1].Any(s => s.Equals("Redist", StringComparison.OrdinalIgnoreCase) || s.Equals("DirectX", StringComparison.OrdinalIgnoreCase)));
    }

    private static string Name(string relative) => relative[(relative.LastIndexOf('\\') + 1)..];
}
