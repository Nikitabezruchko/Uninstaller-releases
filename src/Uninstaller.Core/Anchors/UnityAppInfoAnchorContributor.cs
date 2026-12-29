using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Anchors;

/// <summary>
/// P-100: BEFORE the uninstall records, for every trusted root of a game, what its <c>app.info</c> declares. The search still requires
/// a Full root of the index. Never adds roots. Read-only, synchronous.
/// </summary>
public sealed class UnityAppInfoAnchorContributor(
    IFileSystem fileSystem,
    PathNormalizer normalizer,
    ILogger<UnityAppInfoAnchorContributor> log) : IAnchorContributor
{
    private readonly TrustedInstallRoots _roots = new(fileSystem, normalizer);

    public string Id => "unity-app-info";

    public TargetContribution ContributeToTarget(InstalledProgram program, CatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(snapshot);
        var anchors = new List<ExtraAnchor>();
        foreach (var root in _roots.RootsAndIconFolders(program, snapshot))
        {
            foreach (var declaration in UnityAppInfo.ReadRoot(fileSystem, root.Value, log, claim: false, out _))
            {
                anchors.Add(UnityAppInfo.ToAnchor(declaration, root.Value));
            }
        }

        return anchors.Count == 0 ? TargetContribution.None : new TargetContribution(anchors, []);
    }

    public IReadOnlyList<ForeignRootContribution> ContributeForeignRoots(CatalogSnapshot snapshot) => [];
}
