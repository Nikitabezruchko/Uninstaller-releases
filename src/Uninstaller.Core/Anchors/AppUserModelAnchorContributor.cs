using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Anchors;

/// <summary>An AppUserModelID seen on a shortcut into the program's folder before the uninstall.</summary>
internal sealed record AppUserModelShortcut(string Id, string Target)
{
    public const string AnchorKind = "AppUserModelShortcut";

    public ExtraAnchor ToAnchor() => new(AnchorKind, $"{Id};{Target}");

    public static AppUserModelShortcut? TryParse(ExtraAnchor anchor) =>
        anchor.Kind == AnchorKind && anchor.Value.Split(';', 2) is [var id, var target] ? new(id, target) : null;
}

/// <summary>
/// P-96 (F-029 FR-1d) through the F-027 FR-14 extension: BEFORE the uninstall (the uninstaller removes the shortcuts) records the
/// AppUserModelID of every shortcut whose target lies inside a folder of the program. The provider still requires a Full root of
/// the index. Never adds roots. Read-only, synchronous.
/// </summary>
public sealed class AppUserModelAnchorContributor(
    ISystemEnvironment environment,
    IFileSystem fileSystem,
    PathNormalizer normalizer,
    ILogger<AppUserModelAnchorContributor> log) : IAnchorContributor
{
    private readonly TrustedInstallRoots _roots = new(fileSystem, normalizer);

    public string Id => "app-user-model";

    public TargetContribution ContributeToTarget(InstalledProgram program, CatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(snapshot);
        var roots = _roots.RootsAndIconFolders(program, snapshot).ToList();
        if (roots.Count == 0)
        {
            return TargetContribution.None;
        }

        var anchors = AppUserModelFolder.ReadShortcuts(environment, fileSystem, normalizer, log).Shortcuts
            .Where(s => AppUserModelFolder.IsId(s.Id) && s.Target is { } target && roots.Any(target.IsDescendantOf))
            .Select(s => new AppUserModelShortcut(s.Id, s.Target!.Value).ToAnchor())
            .Distinct()
            .ToList();
        return anchors.Count == 0 ? TargetContribution.None : new TargetContribution(anchors, []);
    }

    public IReadOnlyList<ForeignRootContribution> ContributeForeignRoots(CatalogSnapshot snapshot) => [];
}
