using Microsoft.Extensions.Logging;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Launchers;

/// <summary>
/// F-068 FR-5, FR-6 through the F-027 FR-14 extension: the launcher's data folders, libraries and default roots become foreign roots of
/// the hidden holder record (so they stay protected when the LAUNCHER is a removal target — S-05); a game gets the anchor "id of the game
/// in its launcher". Never adds a target root of a launcher. Synchronous, read-only.
/// </summary>
public sealed class LauncherAnchorContributor(LauncherHub hub, PathNormalizer normalizer, ILogger<LauncherAnchorContributor> log) : IAnchorContributor
{
    public const string GameAnchorKind = "LauncherGameId";

    public string Id => "launchers";

    public TargetContribution ContributeToTarget(InstalledProgram program, CatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(program);
        var data = program.Registrations.IsDefault ? [program.Data] : program.Registrations.Add(program.Data);
        foreach (var d in data)
        {
            if (d is { LauncherRole: LauncherRole.Game or LauncherRole.Application, LauncherId: { Length: > 0 } launcher, LauncherGameId: { Length: > 0 } game })
            {
                return new TargetContribution([new ExtraAnchor(GameAnchorKind, $"{launcher}:{game}")], []);
            }
        }

        return TargetContribution.None;
    }

    public IReadOnlyList<ForeignRootContribution> ContributeForeignRoots(CatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var result = new List<ForeignRootContribution>();
        foreach (var holder in snapshot.Programs.Where(p => p.Data.LauncherRole == LauncherRole.RootsHolder && p.Data.LauncherId is not null))
        {
            var launcher = holder.Data.LauncherId!;
            if (hub.Provider(launcher) is not { } provider)
            {
                continue;
            }

            var scan = hub.LastScan(launcher);
            var raws = provider.DefaultRoots.Concat(scan?.DataRoots ?? []).Concat(scan?.LibraryRoots ?? []);
            foreach (var raw in raws.Where(r => !string.IsNullOrWhiteSpace(r)))
            {
                result.Add(new ForeignRootContribution(holder.Id, ServiceRoot(raw, scan?.ServiceFolderName ?? launcher, launcher)));
            }
        }

        return result;
    }

    /// <summary>FR-5: a volume root is not a valid root (F-027 FR-7); the service subfolder of the launcher inside it is used instead.</summary>
    private string ServiceRoot(string raw, string folderName, string launcher)
    {
        var path = normalizer.Normalize(raw, PathInputKind.Text);
        if (!path.IsSuccess || !path.Value.IsVolumeRoot)
        {
            return raw;
        }

        var safe = LauncherPathChecker.ServiceFolder(folderName, launcher);
        log.LogInformation("Launcher {Launcher}: root '{Raw}' is a volume root; the service folder '{Folder}' is protected instead.", launcher, raw, safe);
        return path.Value.Value.TrimEnd('\\') + @"\" + safe;
    }
}
