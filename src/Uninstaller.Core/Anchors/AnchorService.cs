using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Launchers.Steam;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Msi;
using Uninstaller.Core.Settings;

namespace Uninstaller.Core.Anchors;

/// <summary>
/// F-027: captures the removal targets with their anchors (before any uninstaller runs) and builds the foreign-install index from a
/// catalog snapshot. Read-only (NFR-3): only Get*/Enumerate* of the abstractions. All work runs on the pool (NFR-4); cancellation is
/// checked on every program. Stateless between calls, thread-safe.
/// </summary>
public sealed class AnchorService(
    PathNormalizer normalizer,
    ISystemEnvironment environment,
    IFileSystem fileSystem,
    IRegistry registry,
    IPackageManager packages,
    ISettingsStore settings,
    IEnumerable<IAnchorContributor> contributors,
    ILogger<AnchorService> log) : IAnchorService
{
    internal const string WholePackagesId = "index:packages";
    internal const string PackageIdPrefix = "index:package:";

    private readonly IAnchorContributor[] _contributors = [.. contributors];

    /// <summary>FR-1..FR-10. The primary must be in the snapshot (else InvalidOperationException); a missing additional is skipped
    /// and logged. Duplicates and additionals related to an earlier target are dropped (FR-2).</summary>
    public Task<RemovalTargets> CaptureTargetsAsync(CatalogSnapshot snapshot, ProgramId primary, IReadOnlyList<ProgramId> additional, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(primary);
        ArgumentNullException.ThrowIfNull(additional);
        return Task.Run(() => Capture(snapshot, primary, additional, ct), ct);
    }

    /// <summary>FR-11..FR-13. Any failure except the one of the package manager is an exception: the caller then has NO index and
    /// S-05 rejects every path (fail-closed).</summary>
    public Task<ForeignInstallIndex> BuildIndexAsync(CatalogSnapshot snapshot, RemovalTargets targets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(targets);
        return Task.Run(() => BuildAsync(snapshot, targets, ct), ct);
    }

    internal static readonly ProgramId SearchPlaceholder = new("search:any");

    /// <summary>F-078: a placeholder primary without roots — every program of the snapshot is foreign.</summary>
    public Task<ForeignInstallIndex> BuildForeignOnlyIndexAsync(CatalogSnapshot snapshot, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var targets = new RemovalTargets(ProgramAnchors.Minimal(SearchPlaceholder), []);
        return Task.Run(() => BuildAsync(snapshot, targets, ct), ct);
    }

    private AnchorExtractor CreateExtractor()
    {
        var policy = AnchorPathPolicy.Create(environment, normalizer, settings.Current, log);
        return new AnchorExtractor(normalizer, environment, fileSystem, policy, log);
    }

    private RemovalTargets Capture(CatalogSnapshot snapshot, ProgramId primary, IReadOnlyList<ProgramId> additional, CancellationToken ct)
    {
        var extractor = CreateExtractor();
        var upgradeCodes = MsiUpgradeCodes.Read(registry, log);
        var productCodes = new Dictionary<ProgramId, IReadOnlyCollection<string>>();
        IReadOnlyCollection<string> CodesOf(InstalledProgram p)
        {
            if (!productCodes.TryGetValue(p.Id, out var codes))
            {
                productCodes[p.Id] = codes = extractor.ProductCodesOf(p);
            }

            return codes;
        }

        // FR-2, FR-9: targets in order; the records related to a target are claimed by the FIRST target they relate to.
        var claimed = new HashSet<ProgramId>();
        var chosen = new List<(InstalledProgram Program, List<InstalledProgram> Related)>();
        foreach (var (id, index) in additional.Prepend(primary).Select((id, i) => (id, i)))
        {
            ct.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(id, nameof(additional));
            if (claimed.Contains(id))
            {
                log.LogInformation("Anchors: additional target {Program} is already a target or a related record of one — included once (FR-2).", id);
                continue;
            }

            if (snapshot.Find(id) is not { } program)
            {
                if (index == 0)
                {
                    throw new InvalidOperationException($"The primary program '{id}' is not in the catalog snapshot {snapshot.Version}.");
                }

                log.LogWarning("Anchors: additional target {Program} is not in the catalog snapshot {Version}; skipped.", id, snapshot.Version);
                continue;
            }

            claimed.Add(id);
            var related = RelatedPrograms.Find(program, snapshot.Programs.Where(p => !claimed.Contains(p.Id)), CodesOf, upgradeCodes);
            foreach (var record in related)
            {
                claimed.Add(record.Id);
                log.LogInformation("Anchors: {Related} is a related record of target {Program} (FR-9).", record.Id, id);
            }

            chosen.Add((program, related));
        }

        // P-04 safety O-4: "common publisher" against the programs outside the targets and their related records.
        var otherPublishers = snapshot.Programs.Where(p => !claimed.Contains(p.Id)).Select(p => p.Data.Publisher).ToArray();
        var anchors = new List<ProgramAnchors>(chosen.Count);
        foreach (var (program, related) in chosen)
        {
            ct.ThrowIfCancellationRequested();
            anchors.Add(BuildAnchors(extractor, snapshot, program, related, upgradeCodes, otherPublishers, ct));
        }

        return new RemovalTargets(anchors[0], anchors.Skip(1));
    }

    private ProgramAnchors BuildAnchors(
        AnchorExtractor extractor,
        CatalogSnapshot snapshot,
        InstalledProgram program,
        List<InstalledProgram> related,
        MsiUpgradeCodes upgradeCodes,
        string?[] otherPublishers,
        CancellationToken ct)
    {
        var set = new AnchorSet();
        extractor.Extract(program, isTarget: true, set);
        ImmutableArray<RegistryPath> ownKeys = [.. set.UninstallKeys];
        ImmutableArray<AnchorRoot> ownRoots = [.. set.Roots];
        foreach (var record in related)
        {
            ct.ThrowIfCancellationRequested();
            extractor.Extract(record, isTarget: true, set, includePackage: false);
        }

        var extra = new List<ExtraAnchor>();
        foreach (var contributor in _contributors)
        {
            TargetContribution contribution;
            List<NormalizedPath> roots = [];
            try
            {
                contribution = contributor.ContributeToTarget(program, snapshot) ?? TargetContribution.None;
                if (contribution.Anchors is null || contribution.Roots is null || contribution.Anchors.Any(a => a is null))
                {
                    throw new InvalidOperationException("The contribution has a null list or a null anchor.");
                }

                foreach (var raw in contribution.Roots)
                {
                    if (extractor.AcceptRawRoot(program.Id, raw, RootKind.Target, $"contributor {contributor.Id}") is { } root)
                    {
                        roots.Add(root);
                    }
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogError(e, "Anchors: contributor {Contributor} failed for {Program}; its contribution is dropped (FR-14).", contributor.Id, program.Id);
                continue;
            }

            extra.AddRange(contribution.Anchors.Where(a => !extra.Contains(a)));
            foreach (var root in roots)
            {
                set.AddRoot(root, AnchorRootSource.Contributor);
            }

            // F-057 FR-8: what the component list of Windows Installer names is an install folder of the program.
            if (contributor.Id == MsiFolderAnchorContributor.ContributorId)
            {
                ownRoots = [.. ownRoots.Where(r => !roots.Contains(r.Path)), .. roots.Select(r => new AnchorRoot(r, AnchorRootSource.InstallLocation))];
            }
        }

        var upgrades = set.ProductCodes.SelectMany(upgradeCodes.Find).Distinct(StringComparer.OrdinalIgnoreCase).ToImmutableArray();

        // P-20 safety S2-1: the exe of a command like "steam.exe steam://uninstall/480" is a launcher; unless its folder is named
        // exactly after the program or lies in the program's own install folder, neither it nor its folder is an anchor.
        var name = NameProfile.Create(program.Data.DisplayName, program.Data.Publisher, otherPublishers);
        var installRoots = set.Roots.Where(IsInstallRoot).Select(r => r.Path).ToList();
        var delegated = set.DelegatedExecutables
            .Where(exe => name.Match(exe.Parent!.Name, NameSubject.Directory).Kind != NameMatchKind.ExactProgramName
                && !installRoots.Any(root => exe.Parent!.IsSameOrDescendantOf(root)))
            .ToList();
        var launcherFolders = delegated.Select(exe => exe.Parent!).ToHashSet();
        List<string> words = [.. delegated.Select(exe => Path.GetFileNameWithoutExtension(exe.Name))];
        if (delegated.Count > 0)
        {
            // "Game Steam Edition" must not claim every folder called "Steam": the launcher's word is not the program's.
            name = NameProfile.Create(program.Data.DisplayName, program.Data.Publisher, otherPublishers, ignoredTokens: words);
        }

        foreach (var folder in launcherFolders)
        {
            log.LogInformation("Anchors: {Folder} is the folder of a launcher that {Program} is uninstalled by; not an anchor.", folder, program.Id);
        }

        return new ProgramAnchors(
            program.Id,
            program.DisplayName,
            program.Traits,
            [.. set.Roots.Where(r => r.Source != AnchorRootSource.ExecutableFolder || !launcherFolders.Contains(r.Path))],
            [.. set.Executables.Where(exe => !launcherFolders.Contains(exe.Parent!))],
            [.. set.ProductCodes],
            upgrades,
            [.. set.PackageFamilyNames],
            [.. set.UninstallKeys],
            name,
            [.. extra],
            [.. related.Select(r => r.Id)])
        {
            DedicatedUninstallerFolders = [.. set.DedicatedUninstallerFolders],
            OwnUninstallKeys = ownKeys,
            OwnRoots = [.. ownRoots.Where(own => set.Roots.Any(r => r.Path == own.Path))],
            LauncherWords = [.. words],
        };
    }

    internal static bool IsInstallRoot(AnchorRoot root) =>
        root.Source is AnchorRootSource.InstallLocation or AnchorRootSource.PackageData or AnchorRootSource.Contributor;

    /// <summary>An exe folder of a target that has an install folder of its own and this one is not inside it. A separate folder of a
    /// dedicated uninstaller (F-027 AC-8: "D:\Uninstallers\sr\unins000.exe") does not count — unless it is above the install folder.</summary>
    private static bool IsOutsideInstall(ProgramAnchors anchors, AnchorRoot root) =>
        root.Source == AnchorRootSource.ExecutableFolder
        && anchors.Roots.Any(IsInstallRoot)
        && !anchors.Roots.Any(own => IsInstallRoot(own) && root.Path.IsSameOrDescendantOf(own.Path))
        && (!anchors.DedicatedUninstallerFolders.Contains(root.Path)
            || anchors.Roots.Any(own => IsInstallRoot(own) && own.Path.IsDescendantOf(root.Path)));

    /// <summary>P-20 safety O-2, S2-1: an exe folder outside the target's own install folder, not named exactly after the program and
    /// not covered by a foreign root that would protect it — the folder of a host (steam.exe of a game whose Steam has no record). It
    /// is neither searched nor owned, and its exe is not an own exe.</summary>
    private static bool IsHostFolder(ProgramAnchors anchors, AnchorRoot root, PathTrie foreignTrie) =>
        IsOutsideInstall(anchors, root)
        && foreignTrie.GetOwners(root.Path).Root is null
        && anchors.Name.Match(root.Path.Name, NameSubject.Directory).Kind != NameMatchKind.ExactProgramName;

    private async Task<ForeignInstallIndex> BuildAsync(CatalogSnapshot snapshot, RemovalTargets targets, CancellationToken ct)
    {
        var extractor = CreateExtractor();

        // Exactly the targets and the records related at capture (design decision 1): a record that appeared later is foreign.
        var excluded = new HashSet<ProgramId>();
        foreach (var target in targets.All)
        {
            excluded.Add(target.Program);
            excluded.UnionWith(target.Anchors.RelatedPrograms);
        }

        // P-93: Steam leaves the game's own Uninstall key behind, emptied; the launcher source then reports the same game anew, under
        // another id and without a folder. It is the target itself, told by that very key — not a neighbour owning it (S-06).
        var ownKeys = targets.All.SelectMany(t => t.Anchors.UninstallKeys).Select(k => k.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        excluded.UnionWith(snapshot.Programs
            .Where(p => p.Data is { LauncherId: SteamProvider.LauncherId, LauncherGameId: { } game, InstallLocation: null }
                && p.Id == ProgramIds.Game(SteamProvider.LauncherId, game) && ownKeys.Contains(SteamProvider.UninstallKeyNameOf(game)))
            .Select(p => p.Id));

        var publisherCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var program in snapshot.Programs)
        {
            var clean = NameCleaner.CleanPublisherName(program.Data.Publisher);
            publisherCounts[clean] = publisherCounts.GetValueOrDefault(clean) + 1;
        }

        var foreign = new List<(InstalledProgram Program, AnchorSet Set)>();
        var foreignById = new Dictionary<ProgramId, AnchorSet>();
        foreach (var program in snapshot.Programs)
        {
            ct.ThrowIfCancellationRequested();
            if (excluded.Contains(program.Id))
            {
                continue;
            }

            var set = new AnchorSet();
            extractor.Extract(program, isTarget: false, set);
            foreign.Add((program, set));
            foreignById[program.Id] = set;
        }

        // BUG-P20-01: before the links are followed, a game does not own the folder of the launcher that uninstalls it.
        PruneBorrowedHostFolders(targets, foreignById);
        foreach (var (program, set) in foreign)
        {
            ct.ThrowIfCancellationRequested();
            extractor.AddLinkTargets(program.Id, set);
        }

        AddContributedForeignRoots(extractor, snapshot, foreignById, ct);

        // F-027 FR-11, S-13 (P-49 S1-1): roots added by contributors protect both sides of a link too. Repeating is safe: entries are cached
        // and AddRoot deduplicates.
        foreach (var (id, set) in foreignById)
        {
            ct.ThrowIfCancellationRequested();
            extractor.AddLinkTargets(id, set);
        }

        var foreignIndexed = new List<IndexedProgram>();
        foreach (var (program, set) in foreign)
        {
            var publisher = program.Data.Publisher;
            var common = publisherCounts.GetValueOrDefault(NameCleaner.CleanPublisherName(publisher)) >= 2 ? new[] { publisher } : [];
            foreignIndexed.Add(new IndexedProgram(
                program.Id,
                program.DisplayName,
                null,
                [.. set.Roots.Select(r => r.Path)],
                [.. set.Executables],
                [.. set.ProductCodes],
                [.. set.PackageFamilyNames],
                NameProfile.Create(program.DisplayName, publisher, common))
            {
                HoldsGames = program.IsLauncher || (program.Data.LauncherRole == LauncherRole.RootsHolder
                    && program.Data.LauncherId is not (Packages.ScoopTool.ToolId or Packages.ChocolateyTool.ToolId)),
                InstallRoots = [.. set.Roots.Select(r => r.Path).Where(set.InstallRootPaths.Contains)],
                OwnExecutables = [.. set.Executables.Where(exe => set.BareUninstallers.Contains(exe)
                    || (set.IconExecutables.Contains(exe) && !set.ArgumentExecutables.Contains(exe)))],
            });
        }

        var knownPackages = foreignIndexed.SelectMany(p => p.PackageFamilyNames)
            .Concat(targets.All.SelectMany(t => t.Anchors.PackageFamilyNames))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreignIndexed.AddRange(await PackagesOutsideCatalogAsync(knownPackages, ct).ConfigureAwait(false));

        // S1-1 (FR-8, FR-12): a target root taken only from an exe folder that equals or lies inside a foreign root (and not inside the
        // target's own InstallLocation/PackageData root at least as deep) does not own anything — the foreign program stays the owner.
        var foreignTrie = PathTrie.Build(foreignIndexed);
        var indexed = new List<IndexedProgram>();
        var demoted = new Dictionary<RemovalTarget, HashSet<NormalizedPath>>();
        var hosts = new Dictionary<RemovalTarget, HashSet<NormalizedPath>>();
        var executables = new Dictionary<RemovalTarget, IReadOnlyList<NormalizedPath>>();
        foreach (var target in targets.All)
        {
            var a = target.Anchors;
            var notOwning = a.Roots.Where(root => IsBorrowedExecutableFolder(a, root, foreignTrie)).Select(r => r.Path).ToHashSet();
            foreach (var path in notOwning)
            {
                log.LogInformation("Anchors: executable folder {Root} of target {Program} lies in a foreign root; it owns nothing (FR-12).", path, a.Program);
            }

            demoted[target] = notOwning;
            var hostFolders = a.Roots.Where(root => IsHostFolder(a, root, foreignTrie)).Select(r => r.Path).ToHashSet();
            foreach (var path in hostFolders)
            {
                log.LogInformation("Anchors: executable folder {Root} of target {Program} is outside its install folder; not a root.", path, a.Program);
            }

            hosts[target] = hostFolders;
            executables[target] = [.. a.Executables.Where(exe => !hostFolders.Contains(exe.Parent!))];
            indexed.Add(new IndexedProgram(
                a.Program, a.DisplayName, target, [.. a.Roots.Select(r => r.Path).Where(p => !notOwning.Contains(p) && !hostFolders.Contains(p))],
                [.. executables[target]], a.ProductCodes, a.PackageFamilyNames, a.Name));
        }

        indexed.AddRange(foreignIndexed);
        var trie = PathTrie.Build(indexed);
        var trust = new Dictionary<RemovalTarget, IReadOnlyList<(AnchorRoot Root, RootTrust Trust)>>();
        foreach (var target in targets.All)
        {
            trust[target] = [.. target.Anchors.Roots.Where(root => !hosts[target].Contains(root.Path)).Select(root =>
                (root, demoted[target].Contains(root.Path) ? RootTrust.Reduced : TrustOf(target.Anchors, root, trie, foreignTrie)))];
        }

        return new ForeignInstallIndex(targets, snapshot.Version, foreignIndexed, trie, trust, executables);
    }

    /// <summary>
    /// BUG-P20-01 (P-20 safety O-1): a foreign program's exe-folder root is taken back ONLY when every exe of that program in the folder is a
    /// delegating command ("steam.exe steam://uninstall/N") and another program (a target or a foreign one) has an accepted InstallLocation /
    /// PackageData root exactly on this folder (the host). Anything else — a program without such a host, an own exe in a shared folder, a
    /// path that differs in form — stays a foreign root as before (more foreign roots = more protection).
    /// </summary>
    private void PruneBorrowedHostFolders(RemovalTargets targets, Dictionary<ProgramId, AnchorSet> foreignById)
    {
        var owners = new Dictionary<NormalizedPath, HashSet<ProgramId>>();
        void Collect(ProgramId id, IEnumerable<AnchorRoot> roots)
        {
            foreach (var root in roots.Where(r => r.Source is AnchorRootSource.InstallLocation or AnchorRootSource.PackageData))
            {
                if (!owners.TryGetValue(root.Path, out var ids))
                {
                    owners[root.Path] = ids = [];
                }

                ids.Add(id);
            }
        }

        foreach (var target in targets.All)
        {
            Collect(target.Program, target.Anchors.Roots);
        }

        foreach (var (id, set) in foreignById)
        {
            Collect(id, set.Roots);
        }

        foreach (var (id, set) in foreignById)
        {
            var borrowed = set.Roots
                .Where(r => r.Source == AnchorRootSource.ExecutableFolder
                    && owners.TryGetValue(r.Path, out var ids) && ids.Any(other => other != id)
                    && !(ids.Contains(id))
                    && set.Executables.Where(e => e.Parent == r.Path).All(set.DelegatedExecutables.Contains)
                    && set.Executables.Any(e => e.Parent == r.Path))
                .Select(r => r.Path)
                .ToList();
            // S1-1: a program that has no own InstallLocation/PackageData root outside the borrowed folders keeps them (incomplete but safe).
            var ownRoots = set.Roots.Any(r => r.Source is AnchorRootSource.InstallLocation or AnchorRootSource.PackageData
                && !borrowed.Contains(r.Path));
            if (!ownRoots)
            {
                continue;
            }

            foreach (var folder in borrowed)
            {
                log.LogInformation("Anchors: {Folder} is the folder of the host that uninstalls {Program}; it is not a root of that program (BUG-P20-01).", folder, id);
                set.RemoveBorrowedFolder(folder);
            }
        }
    }

    /// <summary>FR-8/FR-12 exception: an exe-folder root inside (or equal to) a foreign root F, not covered by an own InstallLocation/PackageData
    /// root that lies at F or deeper (nearest enclosing root is foreign → the exe merely lives in another program's folder).</summary>
    private static bool IsBorrowedExecutableFolder(ProgramAnchors anchors, AnchorRoot root, PathTrie foreignTrie)
    {
        if (root.Source != AnchorRootSource.ExecutableFolder || foreignTrie.GetOwners(root.Path).Root is not { } foreignRoot)
        {
            return false;
        }

        return !anchors.Roots.Any(own => own.Source is AnchorRootSource.InstallLocation or AnchorRootSource.PackageData
            && root.Path.IsSameOrDescendantOf(own.Path)
            && own.Path.IsSameOrDescendantOf(foreignRoot));
    }

    private void AddContributedForeignRoots(AnchorExtractor extractor, CatalogSnapshot snapshot, Dictionary<ProgramId, AnchorSet> foreign, CancellationToken ct)
    {
        foreach (var contributor in _contributors)
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<ForeignRootContribution> contributions;
            try
            {
                contributions = contributor.ContributeForeignRoots(snapshot)
                    ?? throw new InvalidOperationException("The contributor returned null.");
                if (contributions.Any(c => c is null || c.Program is null))
                {
                    throw new InvalidOperationException("The contribution has a null element.");
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogError(e, "Anchors: contributor {Contributor} failed on foreign roots; its contribution is dropped (FR-14).", contributor.Id);
                continue;
            }

            foreach (var contribution in contributions)
            {
                if (!foreign.TryGetValue(contribution.Program, out var set))
                {
                    log.LogWarning(
                        "Anchors: contributor {Contributor} gave a root to {Program}, which is not a foreign program of the snapshot; dropped.",
                        contributor.Id,
                        contribution.Program);
                    continue;
                }

                if (extractor.AcceptRawRoot(contribution.Program, contribution.Path, RootKind.Foreign, $"contributor {contributor.Id}") is { } root)
                {
                    set.AddRoot(root, AnchorRootSource.Contributor);
                }
            }
        }
    }

    /// <summary>P-08 safety O-5: Store packages missing from the catalog (frameworks, system-signed …) protect their data folders.
    /// A failure of the package manager or an unreadable package protects the whole Packages folder instead.</summary>
    private async Task<List<IndexedProgram>> PackagesOutsideCatalogAsync(HashSet<string> knownPackages, CancellationToken ct)
    {
        var result = new List<IndexedProgram>();
        var localAppData = environment.GetKnownFolder(KnownFolder.LocalAppData);
        if (localAppData is null)
        {
            log.LogWarning("Anchors: LocalAppData is unknown; Store package folders outside the catalog are not indexed.");
            return result;
        }

        var packagesFolder = $@"{localAppData.TrimEnd('\\')}\Packages";
        var protectAll = false;
        IReadOnlyList<PackageEntry> entries = [];
        try
        {
            entries = await packages.GetInstalledPackagesAsync(ct).ConfigureAwait(false) ?? throw new InvalidOperationException("No package list.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            log.LogWarning(e, "Anchors: Store packages cannot be listed; the whole {Folder} is protected as foreign.", packagesFolder);
            protectAll = true;
        }

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (entry?.Package is not { } package || string.IsNullOrWhiteSpace(package.FamilyName))
            {
                log.LogWarning("Anchors: Store package {Package} cannot be read; the whole {Folder} is protected as foreign.", entry?.FullName, packagesFolder);
                protectAll = true;
                continue;
            }

            var pfn = package.FamilyName;
            if (!knownPackages.Add(pfn) || pfn.IndexOfAny(['\\', '/']) >= 0 || PathSyntax.CheckSegment(pfn) != PathRejectReason.None)
            {
                continue;
            }

            if (normalizer.Normalize($@"{packagesFolder}\{pfn}", PathInputKind.Literal).Value is { } root)
            {
                var name = package.DisplayName ?? package.Name;
                result.Add(new IndexedProgram(
                    new ProgramId(PackageIdPrefix + pfn), name, null, [root], [], [], [pfn], NameProfile.Create(name, package.PublisherDisplayName, []))
                {
                    InstallRoots = [root],
                });
            }
        }

        if (protectAll && normalizer.Normalize(packagesFolder, PathInputKind.Literal).Value is { } all)
        {
            // Protection, not an anchor: deliberately outside the policy. A Store target's own folder is deeper and stays its own.
            result.Add(new IndexedProgram(new ProgramId(WholePackagesId), "Store packages", null, [all], [], [], [], NameProfile.Create(null, null, [])));
        }

        return result;
    }

    /// <summary>FR-8: Full when confirmed by the source, by an own exe at its place (see <see cref="IsConfirmedByExecutable"/>) or by the folder
    /// name; Shared when it looks like a folder of many programs; Reduced when not confirmed or when a foreign root lies strictly below
    /// (container).</summary>
    private static RootTrust TrustOf(ProgramAnchors anchors, AnchorRoot root, PathTrie trie, PathTrie foreignTrie)
    {
        // First: neither an exe nor a foreign root inside makes "D:\\Games" anything but a folder of many programs.
        if (IsSharedFolder(anchors, root, foreignTrie))
        {
            return RootTrust.Shared;
        }

        // A container (foreign root strictly below) or a folder shared with a foreign program (same node, S1-1).
        var owners = trie.GetOwners(root.Path);
        // P-20 safety O-2, S2-1: an exe folder outside the own install folder is never confirmed by the exe inside it.
        if (trie.GetBelow(root.Path).Any(p => p.Target is null) || (root.Path.Equals(owners.Root) && owners.HasForeign)
            || IsOutsideInstall(anchors, root))
        {
            return RootTrust.Reduced;
        }

        // BUG-P20-02 (F-063 FR-7): without an own install root, the folder of an exe is a root with full trust only when confirmed:
        // a separate bare uninstaller ("unins*" without arguments) or a folder named after the program; otherwise it may be a launcher's.
        if (root.Source == AnchorRootSource.ExecutableFolder && !anchors.Roots.Any(IsInstallRoot)
            && !anchors.DedicatedUninstallerFolders.Contains(root.Path) && !IsNamedAfterProgram(anchors, root.Path))
        {
            return RootTrust.Reduced;
        }

        // S-10: right below the volume root a folder with another name ("D:\\Kit") may hold anything; an exe inside is not enough to tick it.
        if (root.Path.Segments.Count == 1 && root.Source != AnchorRootSource.PackageData
            && !IsNamedAfterProgram(anchors, root.Path))
        {
            return RootTrust.Reduced;
        }

        // F-057 FR-12: no known exe lies right in such a folder, its uninstaller under the version folder confirms it. Only after a
        // refusal, and never past the checks above (shared folder, roots of other programs, a folder right below the volume).
        if (IsChromiumFolder(anchors, root.Path))
        {
            return RootTrust.Full;
        }

        if (root.Source is AnchorRootSource.ExecutableFolder or AnchorRootSource.PackageData
            || OwnExecutablesBelow(anchors, root, foreignTrie).Any(exe => IsConfirmedByExecutable(root.Path, exe)))
        {
            return RootTrust.Full;
        }

        return IsNamedAfterProgram(anchors, root.Path) ? RootTrust.Full : RootTrust.Reduced;
    }

    /// <summary>F-057 FR-12: "&lt;...&gt;\Application", whose uninstaller lies under its version folder; only after a refusal or
    /// when the uninstaller is certainly gone (FR-17).</summary>
    internal static bool IsChromiumFolder(ProgramAnchors anchors, NormalizedPath folder) =>
        anchors.ChromiumFolder is { } chromium && folder.Value.Equals(chromium, StringComparison.OrdinalIgnoreCase)
        && folder.Name.Equals("Application", StringComparison.OrdinalIgnoreCase);

    /// <summary>Subfolders in which ONE program keeps its own exe files. An exe deeper in any other subfolder ("D:\\Stuff\\zrb\\zrb.exe") says
    /// whose the subfolder is, not whose the folder above is.</summary>
    private static readonly HashSet<string> StructuralFolders = new(
        [
            "app", "application", "bin", "bin32", "bin64", "binaries", "client", "launcher", "program", "release", "system", "uninst",
            "uninstall", "uninstaller", "win32", "win64", "win-x64", "win-x86", "x64", "x86", "x86_64",
        ],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>S-10: the exe lies in the root itself or in a structural subfolder of it.</summary>
    private static bool IsConfirmedByExecutable(NormalizedPath root, NormalizedPath exe) =>
        exe.Segments.Count == root.Segments.Count + 1 || StructuralFolders.Contains(exe.Segments[root.Segments.Count]);

    /// <summary>P-91: may an exe that no record names be taken for the program's by its place alone? Only right in the install folder or
    /// below nothing but structural and version folders: any other subfolder may hold another program that is in no catalog.</summary>
    internal static bool IsOwnByPlace(NormalizedPath root, NormalizedPath exe) =>
        exe.IsDescendantOf(root) && exe.Segments.Skip(root.Segments.Count).SkipLast(1)
            .All(folder => StructuralFolders.Contains(folder) || IsVersionFolder(folder));

    /// <summary>"1.2.3", "v2.0", "app-1.0.9" (Squirrel).</summary>
    private static bool IsVersionFolder(string name)
    {
        var digits = name.StartsWith("app-", StringComparison.OrdinalIgnoreCase) ? name[4..] : name.TrimStart('v', 'V');
        var parts = digits.Split('.');
        return parts.Length > 1 && parts.All(p => p.Length > 0 && p.All(char.IsAsciiDigit));
    }

    /// <summary>An exe lying in a foreign root confirms nothing (P-11 safety-2 O-7).</summary>
    private static IEnumerable<NormalizedPath> OwnExecutablesBelow(ProgramAnchors anchors, AnchorRoot root, PathTrie foreignTrie) =>
        anchors.Executables.Where(exe => exe.IsDescendantOf(root.Path) && foreignTrie.GetOwners(exe).Programs.Count == 0);

    /// <summary>
    /// S-05, S-10: the recorded folder is evidently wider than the program and not named after it: a name for many programs
    /// (<see cref="SharedFolderNames"/>), the folder of the publisher, a folder right below the volume root with the exe only in a subfolder, or
    /// a folder above another one that IS named after the program. Its neighbours may be in no catalog, so only this keeps them.
    /// </summary>
    private static bool IsSharedFolder(ProgramAnchors anchors, AnchorRoot root, PathTrie foreignTrie)
    {
        if (root.Source == AnchorRootSource.PackageData)
        {
            return false;
        }

        // A word is not enough here: "D:\\Backup" is not the folder of "Iperius Backup", "D:\\Archive" is not the one of "Acme Archive".
        if (SharedFolderNames.Contains(root.Path.Name)
            && anchors.Name.Match(root.Path.Name, NameSubject.Directory) is not { Kind: NameMatchKind.ExactProgramName, SingleWordVariantOnly: false })
        {
            // "...\\Zorbix\\Tools", "...\\Acme\\Tools": a part of the program or a product of the publisher, not a shared folder.
            var belongs = root.Path.Parent is { IsVolumeRoot: false } parent
                && (IsNamedAfterProgram(anchors, parent) || IsPublisherFolder(anchors, parent)
                    || anchors.Roots.Any(own => IsInstallRoot(own) && root.Path.IsDescendantOf(own.Path) && !IsSharedFolder(anchors, own, foreignTrie)));
            if (!belongs)
            {
                return true;
            }
        }

        if (IsNamedAfterProgram(anchors, root.Path))
        {
            return false;
        }

        var executables = OwnExecutablesBelow(anchors, root, foreignTrie).ToList();
        if (executables.Any(exe => IsConfirmedByExecutable(root.Path, exe)))
        {
            return false;
        }

        return IsPublisherFolder(anchors, root.Path)
            || (executables.Count > 0 && root.Path.Segments.Count == 1)
            || executables.Any(exe => Enumerable.Range(root.Path.Segments.Count + 1, exe.Segments.Count - root.Path.Segments.Count - 1)
                .Any(depth => IsNamedAfterProgram(anchors, exe.Prefix(depth)) || HasLauncherWord(anchors, exe.Prefix(depth))));
    }

    /// <summary>The launcher's word is no word of the game, yet "...\\Steam\\game.exe" still marks the folder above it as shared.</summary>
    private static bool HasLauncherWord(ProgramAnchors anchors, NormalizedPath folder)
    {
        foreach (var word in new NameWords(folder.Name))
        {
            if (anchors.LauncherWords.Contains(folder.Name.Substring(word.Start, word.Length), StringComparer.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPublisherFolder(ProgramAnchors anchors, NormalizedPath folder) =>
        anchors.Name.Match(folder.Name, NameSubject.Directory).Kind == NameMatchKind.ExactPublisherName;

    /// <summary>The exact name, or a word of the program name that is not merely the publisher's ("Acme Suite" is no folder of "Acme Viewer").</summary>
    private static bool IsNamedAfterProgram(ProgramAnchors anchors, NormalizedPath folder)
    {
        var match = anchors.Name.Match(folder.Name, NameSubject.Directory);
        return match.Kind == NameMatchKind.ExactProgramName
            || (match.Kind == NameMatchKind.Token
                && match.MatchedTokens.Any(t => anchors.Name.ProgramTokens.Contains(t, StringComparer.OrdinalIgnoreCase)
                    && !anchors.Name.PublisherTokens.Contains(t, StringComparer.OrdinalIgnoreCase)));
    }
}
