using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Anchors;

/// <summary>
/// F-029 FR-1a through the F-027 FR-14 extension: BEFORE the uninstall records, for every trusted root of an Electron program, what its
/// <c>resources\app-update.yml</c> says and whether <c>resources\app.asar</c> is there. The provider still requires a Full root of the
/// index. Never adds roots. Read-only, synchronous.
/// </summary>
public sealed class ElectronUpdaterAnchorContributor(
    IFileSystem fileSystem,
    PathNormalizer normalizer,
    ILogger<ElectronUpdaterAnchorContributor> log) : IAnchorContributor
{
    private readonly TrustedInstallRoots _roots = new(fileSystem, normalizer);

    public string Id => "electron-updater";

    public TargetContribution ContributeToTarget(InstalledProgram program, CatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(snapshot);
        var anchors = new List<ExtraAnchor>();
        foreach (var root in _roots.RootsAndIconFolders(program, snapshot))
        {
            var declaration = ElectronUpdater.Read(fileSystem, root.Value, log);
            var electron = IsElectron(root.Value);
            if (declaration.State != UpdaterState.None || electron)
            {
                anchors.Add(new UpdaterRoot(declaration, electron, root.Value).ToAnchor());
            }
        }

        return anchors.Count == 0 ? TargetContribution.None : new TargetContribution(anchors, []);
    }

    public IReadOnlyList<ForeignRootContribution> ContributeForeignRoots(CatalogSnapshot snapshot) => [];

    private bool IsElectron(string root)
    {
        var path = root.TrimEnd('\\') + @"\resources\app.asar";
        try
        {
            return fileSystem.GetEntry(path) is { IsDirectory: false, IsReparsePoint: false };
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Electron updater: '{Path}' cannot be examined ({Kind}).", path, e.Kind);
            return false;
        }
    }
}
