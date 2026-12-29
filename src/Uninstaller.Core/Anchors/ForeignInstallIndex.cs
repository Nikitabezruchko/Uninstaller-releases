using System.Collections.Immutable;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Anchors;

/// <summary>One program of the index: a removal target (<see cref="Target"/> set) or a foreign program (FR-11). Immutable.</summary>
public sealed class IndexedProgram
{
    internal IndexedProgram(
        ProgramId id,
        string displayName,
        RemovalTarget? target,
        ImmutableArray<NormalizedPath> roots,
        ImmutableArray<NormalizedPath> executables,
        ImmutableArray<string> productCodes,
        ImmutableArray<string> packageFamilyNames,
        NameProfile name)
    {
        Id = id;
        DisplayName = displayName;
        Target = target;
        Roots = roots;
        Executables = executables;
        ProductCodes = productCodes;
        PackageFamilyNames = packageFamilyNames;
        Name = name;
    }

    public ProgramId Id { get; }

    public string DisplayName { get; }

    /// <summary>null = foreign.</summary>
    public RemovalTarget? Target { get; }

    /// <summary>For foreign programs also the resolved targets of root links (FR-11, S-13).</summary>
    public ImmutableArray<NormalizedPath> Roots { get; }

    public ImmutableArray<NormalizedPath> Executables { get; }

    /// <summary>F-078, foreign programs only: the roots that are installation folders. <see cref="Roots"/> also has folders of
    /// uninstallers and icons — enough to PROTECT them, not to prove whose file it is.</summary>
    internal ImmutableArray<NormalizedPath> InstallRoots { get; init; } = [];

    /// <summary>F-078, foreign programs only: exe files that prove ownership (DisplayIcon, own uninstaller without arguments).</summary>
    internal ImmutableArray<NormalizedPath> OwnExecutables { get; init; } = [];


    public ImmutableArray<string> ProductCodes { get; }

    public ImmutableArray<string> PackageFamilyNames { get; }

    public NameProfile Name { get; }

    /// <summary>A launcher or a library of its games (not of a package manager, F-091): a program may lie inside its folder and still
    /// have the folder to itself (F-057 FR-8). False when unknown.</summary>
    internal bool HoldsGames { get; init; }

    public override string ToString() => Target is null ? $"{Id} ({DisplayName}, foreign)" : $"{Id} ({DisplayName}, target)";
}

/// <summary>Owners of a path (FR-12): the programs whose root is the deepest root containing the path. Programs is empty iff Root is null.</summary>
public readonly record struct PathOwners(NormalizedPath? Root, IReadOnlyList<IndexedProgram> Programs)
{
    public IReadOnlyList<IndexedProgram> Programs { get => field ?? []; init => field = value; } = Programs;

    public bool HasTarget => Programs.Any(p => p.Target is not null);

    public bool HasForeign => Programs.Any(p => p.Target is null);
}

/// <summary>
/// F-027 FR-11..FR-13: roots of ALL programs of a catalog snapshot (targets and foreign) in a prefix tree. Immutable, thread-safe.
/// Queries are O(path depth) (NFR-2). Rebuilt from a new snapshot by <see cref="AnchorService.BuildIndexAsync"/> with the same
/// targets; trust of target roots (FR-8) is recomputed on every build.
/// </summary>
public sealed class ForeignInstallIndex
{
    private readonly PathTrie _trie;
    private readonly Dictionary<RemovalTarget, IReadOnlyList<(AnchorRoot Root, RootTrust Trust)>> _trust;

    private readonly Dictionary<RemovalTarget, IReadOnlyList<NormalizedPath>> _executables;

    internal ForeignInstallIndex(
        RemovalTargets targets,
        long catalogVersion,
        IReadOnlyList<IndexedProgram> foreign,
        PathTrie trie,
        Dictionary<RemovalTarget, IReadOnlyList<(AnchorRoot Root, RootTrust Trust)>> trust,
        Dictionary<RemovalTarget, IReadOnlyList<NormalizedPath>>? executables = null)
    {
        _executables = executables ?? [];
        Targets = targets;
        CatalogVersion = catalogVersion;
        Foreign = foreign;
        _trie = trie;
        _trust = trust;
    }

    public RemovalTargets Targets { get; }

    public long CatalogVersion { get; }

    /// <summary>Foreign programs (F-082, S-06): roots, exe, ProductCodes, PFNs, name profiles.</summary>
    public IReadOnlyList<IndexedProgram> Foreign { get; }

    /// <summary>FR-12: the deepest root containing the path, on a segment boundary; all programs with that root.</summary>
    public PathOwners GetOwners(NormalizedPath path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return _trie.GetOwners(path);
    }

    /// <summary>Programs (targets and foreign) with a root STRICTLY below the folder.</summary>
    public IReadOnlyList<IndexedProgram> GetProgramsWithRootsBelow(NormalizedPath folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        return _trie.GetBelow(folder);
    }

    /// <summary>The exe files that are the target's own in THIS build — without those of host folders (a launcher without a record).
    /// Whoever searches traces by exe uses this, not the anchors.</summary>
    /// <exception cref="ArgumentException">The target is not one of <see cref="Targets"/>.</exception>
    public IReadOnlyList<NormalizedPath> GetTargetExecutables(RemovalTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!_trust.ContainsKey(target))
        {
            throw new ArgumentException($"'{target}' is not a target of this index.", nameof(target));
        }

        return _executables.GetValueOrDefault(target) ?? target.Anchors.Executables;
    }

    /// <summary>FR-8: every root of the target with its trust for THIS build.</summary>
    /// <exception cref="ArgumentException">The target is not one of <see cref="Targets"/>.</exception>
    public IReadOnlyList<(AnchorRoot Root, RootTrust Trust)> GetTargetRoots(RemovalTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return _trust.TryGetValue(target, out var roots)
            ? roots
            : throw new ArgumentException($"'{target}' is not a target of this index.", nameof(target));
    }
}
