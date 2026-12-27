using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Anchors;

/// <summary>
/// F-070 FR-2 through the F-027 FR-14 extension: BEFORE the uninstall, for a target with the "game" trait, looks in each root that clearly
/// belongs to it (see <see cref="TrustedInstallRoots"/>) for the marker files of the anti-cheat catalog and stores the anchor
/// "AntiCheat" = "{id};{root};{marker}" (<see cref="AntiCheatMarkers"/>). No marker, an incomplete walk, a non-game — no anchor.
/// Never adds roots. Read-only, synchronous.
/// </summary>
public sealed class AntiCheatAnchorContributor(
    IFileSystem fileSystem,
    PathNormalizer normalizer,
    ILogger<AntiCheatAnchorContributor> log) : IAnchorContributor
{
    private readonly TrustedInstallRoots _roots = new(fileSystem, normalizer);

    public string Id => "anticheat";

    public TargetContribution ContributeToTarget(InstalledProgram program, CatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(snapshot);
        if ((program.Traits & ProgramTraits.Game) == 0)
        {
            return TargetContribution.None;
        }

        var anchors = new List<ExtraAnchor>();
        var trusted = _roots.Roots(
            program,
            snapshot,
            root => log.LogInformation("Anti-cheat: root '{Root}' of {Program} is not clearly the program's own; not searched (FR-2).", root, program.Id));
        foreach (var root in trusted)
        {
            var scan = AntiCheatMarkers.Scan(fileSystem, root.Value);
            foreach (var hit in scan.Hits)
            {
                anchors.Add(new ExtraAnchor(AntiCheatMarkers.AnchorKind, AntiCheatMarkers.FormatAnchor(hit.AntiCheatId, root.Value, hit.Marker)));
            }
        }

        return anchors.Count == 0 ? TargetContribution.None : new TargetContribution(anchors, []);
    }

    public IReadOnlyList<ForeignRootContribution> ContributeForeignRoots(CatalogSnapshot snapshot) => [];
}
