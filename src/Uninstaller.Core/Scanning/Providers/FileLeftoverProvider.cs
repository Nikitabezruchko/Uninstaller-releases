using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Scanning.Providers;

/// <summary>
/// F-029: folders left by the targets — their roots (F-027), the UAC VirtualStore mirror, and folders named after them in the known
/// locations (S-02): the first level and the second level inside a publisher folder of the target, Temp — the first level only.
/// Only PROPOSES (the guard, S-06 and S-10 decide); never enters a reparse point nor a root of a program outside the targets (FR-2);
/// the size is counted later by <see cref="FolderConsolidator"/>. Read-only: GetEntry / EnumerateDirectory only. Stateless, thread-safe.
/// </summary>
public sealed class FileLeftoverProvider(
    ISystemEnvironment environment,
    IFileSystem fileSystem,
    IRegistry registry,
    PathNormalizer normalizer,
    ILogger<FileLeftoverProvider> log) : IFindingProvider
{
    private const string UserConfigFolder = ".config";

    // Folders of many tools or of credentials, never one program's: not proposed by name.
    private static readonly HashSet<string> SharedDotFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        ".config", ".cache", ".local", ".ssh", ".gnupg", ".aws", ".azure", ".kube", ".docker", ".dotnet", ".nuget", ".android", ".templates",
        // AI command-line tools keep their history here and are often not in the list of programs (safety S14-1).
        ".claude", ".codex", ".gemini", ".copilot",
        // Shared folders of developer tools.
        ".vscode", ".git", ".npm", ".cargo", ".rustup", ".gradle", ".m2", ".java", ".conda", ".jupyter",
    };

    public string Id => "files";

    public IReadOnlyList<FindingGroup> Groups { get; } = [FindingGroup.Files];

    public Task<IReadOnlyList<Candidate>> ScanAsync(ScanContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Task.Run(() => Scan(context, ct), ct);
    }

    private IReadOnlyList<Candidate> Scan(ScanContext context, CancellationToken ct)
    {
        if (context.Index is not { } index)
        {
            log.LogInformation("Leftovers (files): no foreign-install index; nothing is proposed.");
            return [];
        }

        var locations = StandardLocations.Create(environment, normalizer, log);
        var result = new List<Candidate>();
        var folders = new SubfolderListing(fileSystem, normalizer, index, log, Id,
            e => context.ReportReadFailure(FindingGroup.Files, e));
        var partial = new PartialNameRule(index);
        foreach (var target in context.ScannedTargets)
        {
            ct.ThrowIfCancellationRequested();
            AddRoots(target, index, locations, context, result);
            AddUpdaterCache(target, index, context, result);
            AddAppUserModelFolders(target, index, partial, context, result);
        }

        // P-100: the company folders of LocalLow proven by the games' app.info (the saves provider proposes what is inside them).
        var studios = UnityStudios.Read(context, index);
        var low = environment.GetKnownFolder(KnownFolder.LocalAppDataLow) is { } raw
            ? normalizer.Normalize(raw, PathInputKind.Literal).Value : null;
        foreach (var location in locations.WithPublishers)
        {
            ScanLocation(location, withPublishers: true, context, location.Equals(low), location.Equals(low) ? studios : [], partial, locations, folders, result, ct);
        }

        if (locations.Temp is { } temp && !locations.WithPublishers.Contains(temp))
        {
            ScanLocation(temp, withPublishers: false, context, lowLocation: false, [], partial, locations, folders, result, ct);
        }

        AddUserConfig(context, index, folders, result, ct);

        // P-100: the same check of the path as the saves provider: a folder a program that stays declares is not proposed by any branch.
        var staying = context.Targets.All.Except(context.ScannedTargets);
        return new UnityClaims(index, staying, environment, fileSystem, normalizer, log, ct).Apply(result);
    }

    /// <summary>FR-1b: the user's settings and data in the profile — the first level of %UserProfile%\.config (the full program name or
    /// "&lt;name&gt;-desktop") and "%UserProfile%\.&lt;name&gt;" (the full name, or the name of the program's own folder when
    /// that one is named exactly after the program: ".VirtualBox" of "...\Oracle\VirtualBox"). Low (never ticked); nothing through a link;
    /// nothing another program is named as.</summary>
    private void AddUserConfig(
        ScanContext context, ForeignInstallIndex index, SubfolderListing folders, List<Candidate> result, CancellationToken ct)
    {
        if (environment.GetKnownFolder(KnownFolder.UserProfile) is not { Length: > 0 } profile
            || normalizer.Normalize(profile.TrimEnd('\\'), PathInputKind.Literal) is not { IsSuccess: true } home)
        {
            return;
        }

        if (normalizer.Normalize($@"{profile.TrimEnd('\\')}\{UserConfigFolder}", PathInputKind.Literal) is { IsSuccess: true } config
            && Entry(config.Value, context) is { IsDirectory: true, IsReparsePoint: false })
        {
            AddProfileFolders(context, index, folders.Of(config.Value), name => name, desktop: true, result, ct);
        }

        if (Entry(home.Value, context) is { IsDirectory: true, IsReparsePoint: false })
        {
            AddProfileFolders(context, index, folders.Of(home.Value),
                name => name.StartsWith('.') && !SharedDotFolders.Contains(name) ? name[1..] : null, desktop: false, result, ct);
        }
    }

    private static void AddProfileFolders(ScanContext context, ForeignInstallIndex index,
        IReadOnlyList<(FileSystemEntry Entry, NormalizedPath Path)>? folders, Func<string, string?> nameOf, bool desktop,
        List<Candidate> result, CancellationToken ct)
    {
        foreach (var (entry, path) in folders ?? [])
        {
            ct.ThrowIfCancellationRequested();
            if (entry.IsReparsePoint || nameOf(entry.Name) is not { } named)
            {
                continue;
            }

            foreach (var target in context.ScannedTargets)
            {
                if (target.Anchors.Name.ExactName is not { } name)
                {
                    continue;
                }

                // S-07: "S.A.M." must not make "sam" its folder (the rule of NameProfile for compact forms).
                var own = NameWords.Compact(name);
                var folder = NameWords.Compact(named);
                var byName = NameWords.RuneCount(own) >= 4
                    && (folder.Equals(own, StringComparison.OrdinalIgnoreCase)
                        || (desktop && folder.Equals(own + "desktop", StringComparison.OrdinalIgnoreCase)));
                if (!byName && (desktop || !IsNamedAsInstallFolder(target, index, folder)))
                {
                    continue;
                }

                bool Named(NameProfile other) => other.ExactNameForms.Select(NameWords.Compact)
                    .Any(f => f.Equals(own, StringComparison.OrdinalIgnoreCase) || f.Equals(folder, StringComparison.OrdinalIgnoreCase));
                if (index.Foreign.Any(p => Named(p.Name)) || index.Targets.All.Any(t => t != target && Named(t.Anchors.Name)))
                {
                    continue;
                }

                var evidence = new Evidence(EvidenceKind.UserConfigFolder, Confidence.Low, target.Program, path.Value,
                    [new(EvidenceDataKeys.Name, entry.Name)], coversContents: true);
                result.Add(new Candidate(new FileSystemTarget(path, IsDirectory: true), FindingGroup.Files, [evidence]));
            }
        }
    }

    /// <summary>FR-1c: the compact name is the one of the target's own trusted install folder, itself named exactly after the program, and no
    /// other program has a folder of that name.</summary>
    private static bool IsNamedAsInstallFolder(RemovalTarget target, ForeignInstallIndex index, string compact)
    {
        bool Same(NormalizedPath root) => !root.IsVolumeRoot && NameWords.Compact(root.Name).Equals(compact, StringComparison.OrdinalIgnoreCase);
        return NameWords.RuneCount(compact) >= 4
            && index.GetTargetRoots(target).Any(r => r.Trust == RootTrust.Full && AnchorService.IsInstallRoot(r.Root)
                && Same(r.Root.Path) && ProgramFolderName.IsExact(target.Anchors.Name, r.Root.Path))
            && !index.Foreign.SelectMany(p => p.Roots).Any(Same)
            && !index.Targets.All.Where(t => t != target).SelectMany(t => t.Anchors.Roots).Any(r => Same(r.Path));
    }

    /// <summary>FR-1 p.1, p.6, p.7: existing roots of the target (High / Low by trust, F-027 FR-8) and their VirtualStore mirrors.</summary>
    private void AddRoots(RemovalTarget target, ForeignInstallIndex index, StandardLocations locations, ScanContext context, List<Candidate> result)
    {
        foreach (var (root, trust) in index.GetTargetRoots(target))
        {
            if (Entry(root.Path, context) is { } entry)
            {
                var evidence = trust != RootTrust.Full
                    ? UnconfirmedRoot(target, root.Path, root.Path, trust)
                    : root.Source == AnchorRootSource.PackageData
                        ? new Evidence(EvidenceKind.PackageFamilyName, Confidence.High, target.Program, root.Path.Value, [new(EvidenceDataKeys.PackageFamilyName, root.Path.Name)], coversContents: true)
                        : new Evidence(EvidenceKind.PathInsideInstallRoot, Confidence.High, target.Program, root.Path.Value, [new(EvidenceDataKeys.Root, root.Path.Value)], coversContents: true);
                result.Add(new Candidate(new FileSystemTarget(root.Path, entry.IsDirectory), FindingGroup.Files, [evidence]));
            }

            // AC-20: %LocalAppData%\VirtualStore\<root without the volume> for roots inside Program Files*.
            if (locations.VirtualStore is not { } store || !locations.ProgramFiles.Any(root.Path.IsDescendantOf))
            {
                continue;
            }

            var mirror = normalizer.Normalize($@"{store.Value}\{string.Join('\\', root.Path.Segments)}", PathInputKind.Literal);
            if (mirror.IsSuccess && Entry(mirror.Value, context) is { } mirrorEntry)
            {
                var evidence = trust != RootTrust.Full
                    ? UnconfirmedRoot(target, mirror.Value, root.Path, trust)
                    : new Evidence(EvidenceKind.VirtualStoreMirror, Confidence.High, target.Program, mirror.Value.Value, [new(EvidenceDataKeys.Root, root.Path.Value)], coversContents: true);
                result.Add(new Candidate(new FileSystemTarget(mirror.Value, mirrorEntry.IsDirectory), FindingGroup.Files, [evidence]));
            }
        }
    }

    /// <summary>FR-1a: the updater cache, a direct child of %LocalAppData% — declared by the program's own update file, or, for an
    /// Electron program without one, named exactly "&lt;full name&gt;-updater". Nothing when anybody else may use it. Medium: ticked,
    /// and S-06 stays fully in force.</summary>
    private void AddUpdaterCache(RemovalTarget target, ForeignInstallIndex index, ScanContext context, List<Candidate> result)
    {
        var seen = target.Anchors.Extra.Select(UpdaterRoot.TryParse).OfType<UpdaterRoot>().ToList();

        // An own file that cannot be understood proves nothing, by either way.
        if (seen.Any(s => s.Declaration.State == UpdaterState.Unknown)
            || environment.GetKnownFolder(KnownFolder.LocalAppData) is not { Length: > 0 } local)
        {
            return;
        }

        var full = index.GetTargetRoots(target).Where(r => r.Trust == RootTrust.Full).Select(r => r.Root.Path.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var declared = seen.Where(s => s.Declaration.State == UpdaterState.Declared).ToList();
        var name = target.Anchors.Name;
        var proofs = declared.Count > 0
            ? declared.Where(s => ElectronUpdater.IsUpdaterFolderName(s.Declaration.Folder) && ElectronUpdater.NamesProgram(name, s.Declaration.Folder))
                .Select(s => (Kind: EvidenceKind.ElectronUpdaterCache, s.Declaration.Folder, s.Root))
            : seen.Where(s => s.IsElectron && name.ExactName is not null)
                .Select(s => (Kind: EvidenceKind.ElectronUpdaterByName, Folder: name.ExactName + ElectronUpdater.Suffix, s.Root));

        foreach (var (kind, folder, root) in proofs.Where(p => full.Contains(p.Root)).DistinctBy(p => p.Folder, StringComparer.OrdinalIgnoreCase))
        {
            if (!ElectronUpdater.IsUpdaterFolderName(folder))
            {
                continue;
            }

            var path = normalizer.Normalize($@"{local.TrimEnd('\\')}\{folder}", PathInputKind.Literal);
            if (!path.IsSuccess || Entry(path.Value, context) is not { IsDirectory: true, IsReparsePoint: false }
                || ClaimedByAnother(target, index, folder, path.Value))
            {
                continue;
            }

            var evidence = new Evidence(kind, Confidence.Medium, target.Program, path.Value.Value,
                [new(EvidenceDataKeys.Name, folder), new(EvidenceDataKeys.Root, root)], coversContents: true);
            result.Add(new Candidate(new FileSystemTarget(path.Value, IsDirectory: true), FindingGroup.Files, [evidence]));
        }
    }

    /// <summary>FR-1d (P-96): a direct child of %LocalAppData% / %AppData% named exactly as the AppUserModelID which a shortcut to an
    /// exe inside a Full root carried before the uninstall. Medium: ticked, and S-06 stays in force for the folder itself.</summary>
    private void AddAppUserModelFolders(RemovalTarget target, ForeignInstallIndex index, PartialNameRule partial, ScanContext context,
        List<Candidate> result)
    {
        var proofs = target.Anchors.Extra.Select(AppUserModelShortcut.TryParse).OfType<AppUserModelShortcut>().ToList();
        var added = new HashSet<NormalizedPath>();
        foreach (var proof in proofs)
        {
            foreach (var known in new[] { KnownFolder.LocalAppData, KnownFolder.RoamingAppData })
            {
                if (PathNormalizer.RestorePath(proof.Target) is not { } exe
                    || !AppUserModelFolder.IsId(proof.Id)
                    || environment.GetKnownFolder(known) is not { Length: > 0 } location
                    || normalizer.Normalize($@"{location.TrimEnd('\\')}\{proof.Id}", PathInputKind.Literal) is not { IsSuccess: true } path
                    || Entry(path.Value, context) is not { IsDirectory: true, IsReparsePoint: false }
                    || !AppUserModelFolder.Holds(index, target, exe, path.Value, partial, environment, fileSystem, normalizer, log,
                        e => context.ReportReadFailure(FindingGroup.Files, e))
                    || !added.Add(path.Value))
                {
                    continue;
                }

                var evidence = new Evidence(EvidenceKind.AppUserModelIdFolder, Confidence.Medium, target.Program, path.Value.Value,
                    [new(EvidenceDataKeys.Name, proof.Id), new(EvidenceDataKeys.ShortcutTarget, proof.Target)], coversContents: true);
                result.Add(new Candidate(new FileSystemTarget(path.Value, IsDirectory: true), FindingGroup.Files, [evidence]));
            }
        }
    }

    /// <summary>Another installed program — foreign or another target — is named as the target or as the folder itself (separators
    /// ignored), lives in the folder, declares it, or has an update file that cannot be understood.</summary>
    private bool ClaimedByAnother(RemovalTarget target, ForeignInstallIndex index, string folder, NormalizedPath path)
    {
        var others = index.Targets.All.Where(t => t != target).ToList();
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { NameWords.Compact(folder) };
        if (target.Anchors.Name.ExactName is { } fullName)
        {
            claimed.Add(NameWords.Compact(fullName));
        }

        bool Named(NameProfile other) => other.ExactNameForms.Any(f => claimed.Contains(NameWords.Compact(f)));
        // A scoped folder is matched by a prefix: any other program whose full name starts it too may be the owner.
        bool Claimant(NameProfile other) =>
            Named(other) || other.ExactNameForms.Concat(other.ProgramTokens).Any(f => ElectronUpdater.StartsScopedName(f, folder));
        if (index.Foreign.Any(p => Claimant(p.Name)) || others.Any(t => Claimant(t.Anchors.Name)))
        {
            return true;
        }

        var roots = index.Foreign.SelectMany(p => p.Roots).Concat(others.SelectMany(t => t.Anchors.Roots.Select(r => r.Path))).Distinct().ToList();
        var executables = index.Foreign.SelectMany(p => p.Executables).Concat(others.SelectMany(t => t.Anchors.Executables));
        bool Claims(UpdaterDeclaration d) =>
            d.State == UpdaterState.Unknown || (d.State == UpdaterState.Declared && d.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase));

        return roots.Any(r => r.IsSameOrDescendantOf(path)) || executables.Any(e => e.IsDescendantOf(path))
            // The files of another target may be gone already: what was seen before the uninstall counts too.
            || others.SelectMany(t => t.Anchors.Extra).Select(UpdaterRoot.TryParse).OfType<UpdaterRoot>().Any(s => Claims(s.Declaration))
            || roots.Any(r => Claims(ElectronUpdater.Read(fileSystem, r.Value, log)));
    }

    /// <summary>Low; a folder of many programs is marked, so that no other evidence covers its contents either (S-10).</summary>
    private static Evidence UnconfirmedRoot(RemovalTarget target, NormalizedPath source, NormalizedPath root, RootTrust trust)
    {
        var shared = trust == RootTrust.Shared;
        List<KeyValuePair<string, string>> data = [new(EvidenceDataKeys.Root, root.Value)];
        if (shared)
        {
            data.Add(new(EvidenceDataKeys.SharedFolder, "1"));
        }

        return new Evidence(EvidenceKind.PathInsideUnconfirmedRoot, Confidence.Low, target.Program, source.Value, data, coversContents: !shared);
    }

    private void ScanLocation(
        NormalizedPath location,
        bool withPublishers,
        ScanContext context,
        bool lowLocation,
        IReadOnlyList<(RemovalTarget Game, UnityDeclaration Declaration)> studios,
        PartialNameRule partial,
        StandardLocations locations,
        SubfolderListing folders,
        List<Candidate> result,
        CancellationToken ct)
    {
        foreach (var (entry, path) in folders.Of(location) ?? [])
        {
            ct.ThrowIfCancellationRequested();
            foreach (var target in context.ScannedTargets)
            {
                var profile = target.Anchors.Name;
                var assessment = profile.Assess(entry.Name, NameSubject.Directory, locations.IsStandardParent(location, profile));
                if (assessment is not { } found || UnityStudios.IsStudioByWords(studios, entry.Name, found))
                {
                    continue;
                }

                // S-10: a folder found by a part of the name may be shared; only the target's folders inside are its own.
                bool Shared(NormalizedPath folder, FileSystemEntry item, NameAssessment by) =>
                    partial.MayBeShared(target, by, item.Name, folder, () => item.IsReparsePoint ? null : folders.Of(folder)?.Select(f => f.Entry.Name));
                var shared = Shared(path, entry, found);
                if (found.Match.Kind != NameMatchKind.ExactPublisherName && !shared)
                {
                    // First level: one generic word of the name is not enough to tick the folder (S-07).
                    var level = found.Match.SingleWordVariantOnly ? found with { Confidence = Confidence.Low } : found;
                    result.Add(NameCandidate(target, path, entry.Name, level));
                    continue;
                }

                // A publisher or a shared folder: the second level, never through a link (FR-2), never in Temp (first level only).
                if (!withPublishers || entry.IsReparsePoint)
                {
                    continue;
                }

                var inner = new List<Candidate>();
                var refused = false; // S-10: a child of the target's name that may be shared - the folder never carries it away
                foreach (var (child, childPath) in folders.Of(path) ?? [])
                {
                    ct.ThrowIfCancellationRequested();
                    if (profile.Assess(child.Name, NameSubject.Directory, locations.IsStandardParent(path, profile)) is not { } childFound
                        || childFound.Match.Kind == NameMatchKind.ExactPublisherName)
                    {
                        continue;
                    }

                    // F-071 FR-3: under a "common" publisher the saves place of a game gives Low at most, as the saves provider does.
                    if (lowLocation && profile.IsCommonPublisher && target.Anchors.Traits.HasFlag(ProgramTraits.Game))
                    {
                        childFound = childFound with { Confidence = Confidence.Low };
                    }

                    if (Shared(childPath, child, childFound))
                    {
                        refused = true;
                    }
                    else if (!shared || PartialNameRule.IsFullName(target, child.Name))
                    {
                        inner.Add(NameCandidate(target, childPath, child.Name, shared ? childFound with { Confidence = Confidence.Low } : childFound));
                    }
                }

                if (inner.Count == 0)
                {
                    // P-93: nothing inside is named after the program, yet its data may be there — shown, never ticked.
                    if (!shared && !refused && locations.Data.Contains(location)
                        && partial.PublisherIsAlone(target, path, PublisherPlaces.Children(profile, environment, fileSystem, registry,
                            normalizer, log, e => context.ReportReadFailure(FindingGroup.Files, e))))
                    {
                        result.Add(PublisherAlone(target, new FileSystemTarget(path, IsDirectory: true), FindingGroup.Files, entry.Name));
                    }

                    continue;
                }

                result.AddRange(inner);
                if (shared)
                {
                    result.Add(NameCandidate(target, path, entry.Name, found, shared: true)); // goes only when it is empty
                }
                else if (PublisherEvidence(target, path.Value, entry.Name) is { } publisher)
                {
                    result.Add(new Candidate(new FileSystemTarget(path, IsDirectory: true), FindingGroup.Files, [publisher]));
                }
            }
        }
    }

    /// <summary>FR-4: exact name Medium / token Low, both covering the contents (a folder shared with other programs is not covered).</summary>
    private static Candidate NameCandidate(RemovalTarget target, NormalizedPath path, string name, NameAssessment found, bool shared = false)
    {
        List<KeyValuePair<string, string>> data =
        [
            found.EvidenceKind == EvidenceKind.NameToken
                ? new(EvidenceDataKeys.Tokens, string.Join(';', found.Match.MatchedTokens))
                : new(EvidenceDataKeys.Name, name),
        ];
        if (shared)
        {
            data.Add(new(EvidenceDataKeys.SharedFolder, "1")); // no other evidence covers the contents either
        }

        var evidence = new Evidence(found.EvidenceKind, found.Confidence, target.Program, path.Value, data, coversContents: !shared);
        return new Candidate(new FileSystemTarget(path, IsDirectory: true), FindingGroup.Files, [evidence]);
    }

    /// <summary>P-93: the publisher's folder / key alone. Low (not ticked), covering: ticked by the user, it goes element by element.</summary>
    internal static Candidate PublisherAlone(RemovalTarget target, FindingTarget found, FindingGroup group, string name) =>
        new(found, group, [new Evidence(EvidenceKind.ExactPublisherName, Confidence.Low, target.Program,
            FindingAssembler.Describe(found), [new(EvidenceDataKeys.Name, name)], coversContents: true)]);

    /// <summary>FR-4 last row + design decision 2: a not common publisher — Medium; common only because another installed program has
    /// it — Low (shown only as skipped, F-082 AC-2); built-in / not distinctive — not a candidate (AC-7). Never covers the contents.
    /// The same rule for a folder and a registry key (F-030).</summary>
    internal static Evidence? PublisherEvidence(RemovalTarget target, string source, string name) => target.Anchors.Name.PublisherCommonness switch
    {
        PublisherCommonness.NotCommon =>
            new Evidence(EvidenceKind.ExactPublisherName, Confidence.Medium, target.Program, source, [new(EvidenceDataKeys.Name, name)]),
        PublisherCommonness.SharedWithInstalledProgram =>
            new Evidence(EvidenceKind.CommonPublisherName, Confidence.Low, target.Program, source, [new(EvidenceDataKeys.Name, name)]),
        _ => null,
    };

    private FileSystemEntry? Entry(NormalizedPath path, ScanContext context)
    {
        try
        {
            return fileSystem.GetEntry(path.Value);
        }
        catch (SystemIoException e)
        {
            context.ReportReadFailure(FindingGroup.Files, e);
            log.LogInformation(e, "Leftovers (files): {Path} cannot be read ({Kind}); skipped.", path, e.Kind);
            return null;
        }
    }
}
