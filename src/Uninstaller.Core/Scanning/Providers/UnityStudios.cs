using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Scanning.Providers;

/// <summary>
/// P-100: what the <c>app.info</c> of the removed Unity games proves about <c>LocalLow</c> — only from a fully trusted root of the game.
/// The company folder is then a studio folder, never a candidate itself; the product folder is the game's own.
/// </summary>
internal static class UnityStudios
{
    public static IReadOnlyList<(RemovalTarget Game, UnityDeclaration Declaration)> Read(ScanContext context, ForeignInstallIndex index)
    {
        var result = new List<(RemovalTarget, UnityDeclaration)>();
        foreach (var game in context.ScannedTargets.Where(t => t.Anchors.Traits.HasFlag(ProgramTraits.Game)))
        {
            IReadOnlyList<(AnchorRoot Root, RootTrust Trust)> roots;
            try
            {
                roots = index.GetTargetRoots(game);
            }
            catch (ArgumentException)
            {
                continue;
            }

            foreach (var extra in game.Anchors.Extra)
            {
                if (UnityAppInfo.TryParse(extra, out var declaration, out var root)
                    && roots.Any(r => r.Trust == RootTrust.Full && string.Equals(r.Root.Path.Value, root, StringComparison.OrdinalIgnoreCase)))
                {
                    result.Add((game, declaration));
                }
            }
        }

        return result;
    }

    /// <summary>A company folder that only looks like the game's by its name ("SUPERHOT_Team" and "SUPERHOT"): it is not proposed.
    /// A folder named exactly as the publisher is a studio folder already and keeps the common rules.</summary>
    public static bool IsStudioByWords(IReadOnlyList<(RemovalTarget Game, UnityDeclaration Declaration)> studios, string folder, NameAssessment found) =>
        found.Match.Kind != NameMatchKind.ExactPublisherName
        && studios.Any(s => s.Declaration.Company.Equals(folder, StringComparison.OrdinalIgnoreCase));
}
