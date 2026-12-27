using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Anchors;

/// <summary>
/// F-072 FR-1 through the F-027 FR-14 extension: BEFORE the uninstall reads <c>steam_appid.txt</c> (and <c>steam_settings\steam_appid.txt</c>)
/// in the InstallLocation of the target and stores the anchor "SteamAppId" = "{AppID};{root}". Trust of a root (FR-8) is known only to the
/// index, so a root is read only when it looks fully trusted (named after the program, or its DisplayIcon exe lies directly in it; an approximation of
/// FR-8: a root in a shared folder is read, but the provider still requires a Full root of the index, so nothing else is used). Never adds roots. Read-only, synchronous.
/// </summary>
public sealed class SteamAppIdAnchorContributor(
    IFileSystem fileSystem,
    PathNormalizer normalizer,
    ILogger<SteamAppIdAnchorContributor> log) : IAnchorContributor
{
    private readonly TrustedInstallRoots _roots = new(fileSystem, normalizer);

    public string Id => "steam-appid";

    public TargetContribution ContributeToTarget(InstalledProgram program, CatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(snapshot);
        var anchors = new List<ExtraAnchor>();
        var trusted = _roots.Roots(
            program,
            snapshot,
            root => log.LogInformation("Steam AppID: root '{Root}' of {Program} is not clearly the program's own; steam_appid.txt is not read (FR-1).", root, program.Id));
        foreach (var root in trusted)
        {
            if (SteamAppId.ReadRoot(fileSystem, root.Value, log) is { } id)
            {
                anchors.Add(new ExtraAnchor(SteamAppId.AnchorKind, SteamAppId.FormatAnchor(id, root.Value)));
            }
        }

        return anchors.Count == 0 ? TargetContribution.None : new TargetContribution(anchors, []);
    }

    public IReadOnlyList<ForeignRootContribution> ContributeForeignRoots(CatalogSnapshot snapshot) => [];
}
