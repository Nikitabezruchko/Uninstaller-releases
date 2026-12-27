namespace Uninstaller.Core.Programs.Games;

internal enum FolderKind
{
    None,
    Launcher,
    AntiCheat,
    Game,
}

/// <summary>
/// F-067 FR-3..FR-6 as a function of the facts of one folder (used by <see cref="GameDetectionEnricher"/>):
/// the main exe of a launcher in the root, then at least two groups of signs, then an anti-cheat installer without any group.
/// </summary>
internal static class FolderGameClassifier
{
    public static FolderKind Classify(FolderFacts facts, Func<bool> groupD)
    {
        var rootFiles = facts.Files.Where(f => !f.Contains('\\')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (GameSignatures.Launchers.Any(l => l.MainExecutables.Any(rootFiles.Contains)))
        {
            return FolderKind.Launcher;
        }

        var count = GameSignatureGroups.Count(GameSignatureGroups.Evaluate(facts, groupD));
        if (count >= 2)
        {
            return FolderKind.Game;
        }

        return count == 0 && GameSignatures.AntiCheats.Any(a => a.Installers.Any(rootFiles.Contains))
            ? FolderKind.AntiCheat
            : FolderKind.None;
    }
}
