using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Games;

namespace Uninstaller.Core.Scanning.Providers;

/// <summary>
/// F-070: the shared folder and the service of an anti-cheat (<see cref="AntiCheatCatalog"/>, S-02) that a removed game used (the anchor
/// "AntiCheat" read BEFORE the uninstall, FR-2) — and only when no program that stays can use it (FR-3: the list of programs is complete, every
/// remaining game can be checked, no marker of the same anti-cheat in any remaining program, no installed anti-cheat of the same family).
/// Otherwise the existing folders are shown as "skipped" with the reason. Kernel drivers are only shown (FR-5), never proposed. Medium, selected
/// by S-11 like any other (removal of the service — F-050, <see cref="ServiceLocations"/>). Without an anchor nothing is read at all. Read-only.
/// A link is a candidate itself and is never entered (S-13). Stateless, thread-safe.
/// </summary>
public sealed class AntiCheatLeftoverProvider(
    IServiceManager services,
    ISystemEnvironment environment,
    IFileSystem fileSystem,
    PathNormalizer normalizer,
    ILogger<AntiCheatLeftoverProvider> log) : IFindingProvider
{
    private const string Area = "anti-cheat";

    public string Id => "anticheat";

    public IReadOnlyList<FindingGroup> Groups { get; } = [FindingGroup.Files, FindingGroup.Services];

    private sealed record Use(RemovalTarget Target, AntiCheatEntry Entry, string Marker);

    private sealed record Folder(NormalizedPath Path, bool IsLink, string? Foreign = null);

    private sealed record Place(AntiCheatEntry Entry, IReadOnlyList<Use> Uses, IReadOnlyList<Folder> Folders, SkipReason? Blocked);

    public async Task<IReadOnlyList<Candidate>> ScanAsync(ScanContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Index is not { } index)
        {
            return [];
        }

        // FR-2: no anchor — nothing is looked at (no file, no service, no other program).
        var uses = new List<Use>();
        foreach (var target in context.ScannedTargets)
        {
            uses.AddRange(Anchored(target, index));
        }

        if (uses.Count == 0)
        {
            return [];
        }

        var places = new List<Place>();
        var scans = new Dictionary<string, MarkerScan>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in uses.GroupBy(u => u.Entry.Id))
        {
            ct.ThrowIfCancellationRequested();
            var entry = group.First().Entry;
            var folders = Folders(entry, index);
            if (folders.Count == 0)
            {
                continue; // nothing of this anti-cheat is left in the shared places: nothing to propose or to show
            }

            places.Add(new Place(entry, [.. group], folders, InUse(context, index, entry, scans, ct)));
        }

        var result = new List<Candidate>();
        foreach (var place in places)
        {
            foreach (var use in place.Uses)
            {
                foreach (var folder in place.Folders)
                {
                    result.Add(FolderCandidate(use, folder, place.Blocked));
                }
            }
        }

        var open = places.Where(p => p.Blocked is null && p.Folders.Any(f => !f.IsLink && f.Foreign is null)).ToList();
        if (open.Count > 0)
        {
            await AddServicesAsync(open, result, ct).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>FR-2: the anchors of the target whose root is a fully trusted root of the target in THIS index.</summary>
    private IEnumerable<Use> Anchored(RemovalTarget target, ForeignInstallIndex index)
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

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var extra in target.Anchors.Extra)
        {
            if (!AntiCheatMarkers.TryParseAnchor(extra, out var id, out var root, out var marker))
            {
                continue;
            }

            if (!roots.Any(r => r.Trust == RootTrust.Full && string.Equals(r.Root.Path.Value, root, StringComparison.OrdinalIgnoreCase)))
            {
                log.LogInformation("Leftovers (anti-cheat): root '{Root}' of {Program} is not fully trusted; anchor '{Id}' not used (FR-2).", root, target.Program, id);
            }
            else if (seen.Add(id) && AntiCheatCatalog.Find(id) is { } entry)
            {
                yield return new Use(target, entry, marker);
            }
        }
    }

    /// <summary>FR-4 (a): the existing shared folders of the entry — a real folder or a link (the link is a candidate itself, never entered).</summary>
    private List<Folder> Folders(AntiCheatEntry entry, ForeignInstallIndex index)
    {
        var result = new List<Folder>();
        foreach (var path in AntiCheatCatalog.ResolveFolders(entry, environment, normalizer))
        {
            try
            {
                if (fileSystem.GetEntry(path.Value) is not { IsDirectory: true } found
                    || !string.Equals(found.Name, path.Name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var owners = index.GetOwners(path);
                if (owners.Programs.Count > 0 && !owners.HasTarget)
                {
                    // R1-2: the folder is the root of an installed program: shown as "in use" by it (the guard may still drop the row, S-05).
                    result.Add(new Folder(path, found.IsReparsePoint, owners.Programs[0].DisplayName));
                    continue;
                }

                result.Add(new Folder(path, found.IsReparsePoint));
            }
            catch (SystemIoException e)
            {
                log.LogInformation(e, "Leftovers (anti-cheat): '{Path}' cannot be examined ({Kind}); skipped.", path, e.Kind);
            }
        }

        return result;
    }

    /// <summary>FR-3: null = nobody else can use the anti-cheat; otherwise the reason (the first fail-closed reason, a real user first).</summary>
    private SkipReason? InUse(ScanContext context, ForeignInstallIndex index, AntiCheatEntry entry, Dictionary<string, MarkerScan> scans, CancellationToken ct)
    {
        var sources = context.Catalog.Sources;
        if (sources.IsEmpty || sources.Values.Any(s => s.State != SourceState.Loaded))
        {
            log.LogInformation("Leftovers (anti-cheat): the program list is incomplete; {Id} is not proposed (FR-3).", entry.Id);
            return SkipReason.Create(SkipReasonKind.AntiCheatCatalogIncomplete);
        }

        var catalog = context.Catalog.Programs.ToDictionary(p => p.Id);
        SkipReason? cannotVerify = null;
        foreach (var program in index.Foreign)
        {
            ct.ThrowIfCancellationRequested();
            var known = catalog.GetValueOrDefault(program.Id);
            if (known is not null && (known.Traits & ProgramTraits.AntiCheat) != 0
                && GameSignatures.AntiCheats.Any(a => a.Id == entry.LabelId && GameSignatures.NameStartsWith(known.DisplayName, a.Names)))
            {
                log.LogInformation("Leftovers (anti-cheat): {Program} is an installed anti-cheat of the same family; {Id} is not proposed.", program.Id, entry.Id);
                return Reason(SkipReasonKind.AntiCheatInUse, program.DisplayName);
            }

            var isGame = known is not null && (known.Traits & ProgramTraits.Game) != 0;
            var verified = true;
            var isGameOrUnknown = false; // not a game, but a marker place cannot be read
            foreach (var root in program.Roots)
            {
                if (!scans.TryGetValue(root.Value, out var scan))
                {
                    scans[root.Value] = scan = AntiCheatMarkers.Scan(fileSystem, root.Value, ct);
                }

                if (scan.Has(entry.Id))
                {
                    log.LogInformation("Leftovers (anti-cheat): {Program} uses {Id}; not proposed (FR-3).", program.Id, entry.Id);
                    return Reason(SkipReasonKind.AntiCheatInUse, program.DisplayName);
                }

                // S1-1: the typical places of the markers are looked at directly, whatever the walk budget; a link / error there is "cannot tell".
                switch (AntiCheatMarkers.Probe(fileSystem, root.Value, entry))
                {
                    case AntiCheatMarkers.Proof.Found:
                        log.LogInformation("Leftovers (anti-cheat): {Program} uses {Id}; not proposed (FR-3).", program.Id, entry.Id);
                        return Reason(SkipReasonKind.AntiCheatInUse, program.DisplayName);
                    case AntiCheatMarkers.Proof.Unknown:
                        verified = false;
                        isGameOrUnknown = true;
                        break;
                }

                verified &= scan.Complete || !isGame; // a game must be walked completely; for others the direct look above decides
            }

            if ((isGame || isGameOrUnknown) && (program.Roots.IsDefaultOrEmpty || !verified))
            {
                log.LogInformation("Leftovers (anti-cheat): the folder of the game {Program} cannot be checked; {Id} is not proposed (FR-3).", program.Id, entry.Id);
                cannotVerify ??= Reason(SkipReasonKind.AntiCheatCannotVerify, program.DisplayName);
            }
        }

        return cannotVerify;
    }

    private static SkipReason Reason(SkipReasonKind kind, string program) =>
        SkipReason.Create(kind, [new(EvidenceDataKeys.Program, program)]);

    private Candidate FolderCandidate(Use use, Folder folder, SkipReason? blocked)
    {
        var evidence = new Evidence(
            EvidenceKind.AntiCheatShared,
            Confidence.Medium,
            use.Target.Program,
            folder.Path.Value,
            Data(use, folder.Path),
            coversContents: true);
        return new Candidate(new FileSystemTarget(folder.Path, IsDirectory: true), FindingGroup.Files, [evidence], skip: folder.Foreign is { } owner ? Reason(SkipReasonKind.AntiCheatInUse, owner) : blocked);
    }

    private static List<KeyValuePair<string, string>> Data(Use use, NormalizedPath folder) =>
    [
        new(EvidenceDataKeys.AntiCheat, use.Entry.Id),
        new(EvidenceDataKeys.Marker, use.Marker),
        new(EvidenceDataKeys.Root, folder.Value),
    ];

    /// <summary>FR-4 (b), FR-5: services (proposed) and drivers (only shown) whose image lies in a real shared folder of the entry.</summary>
    private async Task AddServicesAsync(List<Place> open, List<Candidate> result, CancellationToken ct)
    {
        var listing = await services.GetServicesAsync(ct).ConfigureAwait(false);
        var wanted = new List<string>();
        foreach (var place in open)
        {
            foreach (var item in listing)
            {
                if ((item.Kind == ServiceKind.OwnProcess && place.Entry.Services.Contains(item.Name, StringComparer.OrdinalIgnoreCase))
                    || (item.Kind == ServiceKind.Driver && place.Entry.Drivers.Contains(item.Name, StringComparer.OrdinalIgnoreCase)))
                {
                    wanted.Add(item.Name);
                }
            }
        }

        if (wanted.Count == 0)
        {
            return;
        }

        if (environment.GetKnownFolder(KnownFolder.Windows) is not { } windowsFolder
            || normalizer.Normalize(windowsFolder, PathInputKind.Literal) is not { IsSuccess: true } windows)
        {
            log.LogInformation("Leftovers (anti-cheat): the Windows folder is unknown; no service is proposed (S-03).");
            return;
        }

        var reads = await services.GetConfigurationsAsync([.. wanted.Distinct(StringComparer.OrdinalIgnoreCase)], ct).ConfigureAwait(false);
        foreach (var read in reads)
        {
            ct.ThrowIfCancellationRequested();
            if (read.Error is { } error)
            {
                log.LogInformation("Leftovers (anti-cheat): service '{Name}' cannot be read ({Kind}); skipped.", read.Name, error);
                continue;
            }

            if (read.Configuration is not { } configuration)
            {
                continue;
            }

            foreach (var place in open)
            {
                Service(place, configuration, windows.Value, result);
            }
        }
    }

    private void Service(Place place, ServiceConfiguration service, NormalizedPath windows, List<Candidate> result)
    {
        var isDriver = service.Kind == ServiceKind.Driver && place.Entry.Drivers.Contains(service.Name, StringComparer.OrdinalIgnoreCase);
        var isService = service.Kind == ServiceKind.OwnProcess && place.Entry.Services.Contains(service.Name, StringComparer.OrdinalIgnoreCase);
        if (!isDriver && !isService)
        {
            return;
        }

        // FR-4: ImagePath is the file inside a REAL shared folder of the entry, else the service is not ours.
        var image = isDriver ? DriverImage(service.BinaryPath) : ServiceLocations.ExeOf(service.BinaryPath, normalizer);
        if (image is not { } exe || exe.IsSameOrDescendantOf(windows))
        {
            return;
        }

        var folder = place.Folders.FirstOrDefault(f => !f.IsLink && f.Foreign is null && exe.IsDescendantOf(f.Path));
        if (folder is null || !ScanChecks.LinkFree(fileSystem, exe, log, Area) || !ScanChecks.TargetUsable(fileSystem, exe, log, Area))
        {
            return;
        }

        foreach (var use in place.Uses)
        {
            var data = Data(use, folder.Path);
            if (isDriver)
            {
                // FR-5: only a row "skipped", never selectable, never removed by this program.
                result.Add(new Candidate(new ServiceTarget(service.Name), FindingGroup.Services,
                    [new Evidence(EvidenceKind.AntiCheatShared, Confidence.Medium, use.Target.Program, $"service:{service.Name}", data)],
                    skip: SkipReason.Create(SkipReasonKind.AntiCheatDriver)));
                continue;
            }

            data.Add(new(EvidenceDataKeys.ServiceCommand, service.BinaryPath!));
            result.Add(new Candidate(new ServiceTarget(service.Name), FindingGroup.Services,
                [new Evidence(EvidenceKind.AntiCheatShared, Confidence.Medium, use.Target.Program, $"service:{service.Name}", data)],
                [exe, .. ServiceLocations.ArgumentPathsOf(service.BinaryPath, normalizer)])); // S-06: arguments too
        }
    }

    /// <summary>The image of a driver: an NT path "\??\C:\..." or a plain path; anything with a variable or relative proves nothing.</summary>
    private NormalizedPath? DriverImage(string? image)
    {
        if (string.IsNullOrWhiteSpace(image))
        {
            return null;
        }

        var text = image.Trim();
        if (text.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            text = text[4..];
        }

        if (text.Contains('%', StringComparison.Ordinal))
        {
            return null;
        }

        var path = normalizer.Normalize(text, PathInputKind.Literal);
        return path.IsSuccess ? path.Value : null;
    }
}
