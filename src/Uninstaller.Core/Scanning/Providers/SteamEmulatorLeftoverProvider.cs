using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Scanning.Providers;

/// <summary>
/// F-072: data of a game that ran through a Steam emulator, in the SHARED folders of the emulators (<see cref="SteamEmulatorFolders"/>, S-02).
/// The only candidate is a direct subfolder whose name is exactly the AppID of the target (FR-3) — the AppID comes from the anchor
/// "SteamAppId" read BEFORE the uninstall (<see cref="SteamAppIdAnchorContributor"/>) and is used only when its root is a fully trusted root
/// of the target (FR-1) and the AppID is not shared with a program that stays (FR-4). Medium at most, group "Saves" (ticked by the common rules of S-11).
/// Read-only: GetEntry / ReadAllBytes only; a link is a candidate itself and is never entered (S-13). Stateless, thread-safe.
/// </summary>
public sealed class SteamEmulatorLeftoverProvider(
    ISystemEnvironment environment,
    IFileSystem fileSystem,
    PathNormalizer normalizer,
    ILogger<SteamEmulatorLeftoverProvider> log) : IFindingProvider
{
    public string Id => "steam-emulators";

    public IReadOnlyList<FindingGroup> Groups { get; } = [FindingGroup.Saves];

    public Task<IReadOnlyList<Candidate>> ScanAsync(ScanContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Task.Run(() => Scan(context, ct), ct);
    }

    private IReadOnlyList<Candidate> Scan(ScanContext context, CancellationToken ct)
    {
        if (context.Index is not { } index)
        {
            return [];
        }

        var wanted = new List<(RemovalTarget Target, int AppId)>();
        foreach (var target in context.ScannedTargets)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var appId in TrustedAppIds(target, index).Distinct())
            {
                wanted.Add((target, appId));
            }
        }

        if (wanted.Count == 0)
        {
            return [];
        }

        var shared = SharedWithOthers(index, ct);
        var places = Places();
        var result = new List<Candidate>();
        foreach (var (target, appId) in wanted)
        {
            if (appId == SteamAppId.Spacewar || shared.Contains(appId))
            {
                log.LogInformation("Leftovers (steam emulators): AppID {AppId} of {Program} is shared; not used (FR-4).", appId, target.Program);
                continue;
            }

            foreach (var place in places)
            {
                ct.ThrowIfCancellationRequested();
                if (Find(place, appId, index) is { } path)
                {
                    result.Add(Candidate(target, appId, place, path));
                }
            }
        }

        return result;
    }

    /// <summary>FR-1: anchors whose root is a fully trusted root of the target in THIS index; the others are not used.</summary>
    private IEnumerable<int> TrustedAppIds(RemovalTarget target, ForeignInstallIndex index)
    {
        IReadOnlyList<(AnchorRoot Root, RootTrust Trust)> roots;
        try
        {
            roots = index.GetTargetRoots(target);
        }
        catch (ArgumentException)
        {
            yield break;
        }

        foreach (var extra in target.Anchors.Extra)
        {
            if (!SteamAppId.TryParseAnchor(extra, out var appId, out var root))
            {
                continue;
            }

            if (roots.Any(r => r.Trust == RootTrust.Full && string.Equals(r.Root.Path.Value, root, StringComparison.OrdinalIgnoreCase)))
            {
                yield return appId;
            }
            else
            {
                log.LogInformation("Leftovers (steam emulators): root '{Root}' of {Program} is not fully trusted; AppID {AppId} not used (FR-1).", root, target.Program, appId);
            }
        }
    }

    /// <summary>FR-4 (R1-3): AppIDs found in the roots of the programs that stay (the root and steam_settings, as for the target).</summary>
    private HashSet<int> SharedWithOthers(ForeignInstallIndex index, CancellationToken ct)
    {
        var ids = new HashSet<int>();
        var seen = new HashSet<NormalizedPath>();
        foreach (var program in index.Foreign)
        {
            foreach (var root in program.Roots.Where(seen.Add))
            {
                ct.ThrowIfCancellationRequested();
                if (SteamAppId.ReadRoot(fileSystem, root.Value, log) is { } id)
                {
                    ids.Add(id);
                }
            }
        }

        return ids;
    }

    /// <summary>FR-3: the direct subfolder named exactly as the AppID (not a file); a link is returned as is, never entered.</summary>
    private NormalizedPath? Find(NormalizedPath place, int appId, ForeignInstallIndex index)
    {
        var name = appId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            // The shared folder must be a real folder: a query through a link would leave the list of FR-2.
            if (fileSystem.GetEntry(place.Value) is not { IsDirectory: true, IsReparsePoint: false })
            {
                return null;
            }

            if (fileSystem.GetEntry($@"{place.Value}\{name}") is not { IsDirectory: true } entry
                || !string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var path = normalizer.Normalize(entry.Path, PathInputKind.Literal);
            if (!path.IsSuccess)
            {
                log.LogInformation("Leftovers (steam emulators): '{Path}' is not a path ({Reason}); skipped.", entry.Path, path.Reason);
                return null;
            }

            var owners = index.GetOwners(path.Value);
            return owners.Programs.Count > 0 && !owners.HasTarget ? null : path.Value; // S-05
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Leftovers (steam emulators): {Folder} cannot be examined ({Kind}); skipped.", place, e.Kind);
            return null;
        }
    }

    private static Candidate Candidate(RemovalTarget target, int appId, NormalizedPath place, NormalizedPath path)
    {
        var evidence = new Evidence(
            EvidenceKind.SteamEmulatorAppId,
            Confidence.Medium,
            target.Program,
            path.Value,
            [
                new(EvidenceDataKeys.SteamAppId, appId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new(EvidenceDataKeys.Root, place.Value),
            ],
            coversContents: true);
        return new Candidate(new FileSystemTarget(path, IsDirectory: true), FindingGroup.Saves, [evidence]);
    }

    /// <summary>FR-2 (S-02): shared folders of the CURRENT user / machine; an unknown known folder is skipped and logged.</summary>
    private List<NormalizedPath> Places()
    {
        var places = new List<NormalizedPath>();
        foreach (var folder in SteamEmulatorFolders.All)
        {
            if (environment.GetKnownFolder(folder.Base) is not { } baseFolder)
            {
                log.LogInformation("Leftovers (steam emulators): known folder {Folder} is unknown; it is not searched.", folder.Base);
                continue;
            }

            var raw = $@"{baseFolder.TrimEnd('\\')}\{folder.Relative}";
            var path = normalizer.Normalize(raw, PathInputKind.Literal);
            if (!path.IsSuccess)
            {
                log.LogInformation("Leftovers (steam emulators): '{Path}' is not a path ({Reason}); it is not searched.", raw, path.Reason);
            }
            else if (!places.Contains(path.Value))
            {
                places.Add(path.Value);
            }
        }

        return places;
    }
}
