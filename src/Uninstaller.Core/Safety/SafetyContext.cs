using System.Collections.Concurrent;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Settings;

namespace Uninstaller.Core.Safety;

/// <summary>
/// Context of one scan or one removal run. Holds the Evaluate cache: create ONE per scan; Recheck never reads that cache (the one
/// exception to "everything afresh" is the folder lists of <see cref="ForSubtree"/>).
/// <see cref="Index"/> (F-027) is required by S-05: without it every file target is rejected (fail-closed). For Recheck the caller
/// passes a context with an index built from the CURRENT catalog snapshot (FR-16). Thread-safe.
/// </summary>
public sealed class SafetyContext
{
    /// <summary>Foreign-install index of the run; null = not built (S-05 rejects every path).</summary>
    public ForeignInstallIndex? Index { get; init; }

    /// <summary>The removal targets the index was built for.</summary>
    public RemovalTargets? Targets => Index?.Targets;

    internal bool IsRestore { get; init; }

    internal EvaluationCache Cache { get; } = new();

    private Lazy<SharedFileData>? _sharedFiles;
    private SafetyContext? _run;

    /// <summary>S-14 (P-108): the folder lists Recheck reads once while the elements of ONE subfolder which goes whole are
    /// checked; null everywhere else. Key is ordinal. Only lists - every rule still judges every element.</summary>
    internal Dictionary<string, DirectoryListing>? Listings { get; private init; }

    /// <summary>A context for the element checks of one subfolder: the index and the S-09 data of this one, folder lists of its
    /// own. Drop it before anything is moved. Not thread-safe.</summary>
    internal SafetyContext ForSubtree() =>
        new() { Index = Index, IsRestore = IsRestore, _run = this, Listings = new(StringComparer.Ordinal) };

    /// <summary>ADR-010 p.5 (ed. 2): S-09 data of the run, built once per context; read by Evaluate AND Recheck (the counters
    /// themselves are re-read by Recheck). A build failure is cached too: every file is then rejected (CheckFailed).</summary>
    internal SharedFileData GetSharedFileData(Func<SharedFileData> build)
    {
        if (_run is not null)
        {
            return _run.GetSharedFileData(build);
        }

        var lazy = Volatile.Read(ref _sharedFiles);
        if (lazy is null)
        {
            var created = new Lazy<SharedFileData>(build, LazyThreadSafetyMode.ExecutionAndPublication);
            lazy = Interlocked.CompareExchange(ref _sharedFiles, created, null) ?? created;
        }

        return lazy.Value;
    }
}

/// <summary>Evaluate-only data of one scan (ADR-010 p.5). Errors are cached too: a scan sees one consistent answer.</summary>
internal sealed class EvaluationCache
{
    private readonly ConcurrentDictionary<string, Lazy<DirectoryListing>> _listings = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<char, Lazy<string?>> _driveAliases = new();
    private readonly ConcurrentDictionary<char, Lazy<bool>> _supported = new();
    private Lazy<ProtectedPathSet>? _protectedPaths;
    private QuarantineEntry? _quarantine;

    /// <summary>Key is ordinal: in a case-sensitive folder "App" and "app" are different folders.</summary>
    public DirectoryListing GetListing(string directory, Func<string, DirectoryListing> load) =>
        _listings.GetOrAdd(directory, d => new Lazy<DirectoryListing>(() => load(d), LazyThreadSafetyMode.ExecutionAndPublication)).Value;

    public bool SupportsVolume(char driveLetter, Func<bool> load) =>
        _supported.GetOrAdd(char.ToUpperInvariant(driveLetter), _ => new Lazy<bool>(load)).Value;

    public string? GetDriveAlias(char driveLetter, Func<string?> load) =>
        _driveAliases.GetOrAdd(char.ToUpperInvariant(driveLetter), _ => new Lazy<string?>(load, LazyThreadSafetyMode.ExecutionAndPublication)).Value;

    public ProtectedPathSet GetProtectedPaths(Func<ProtectedPathSet> build)
    {
        var lazy = Volatile.Read(ref _protectedPaths);
        if (lazy is null)
        {
            var created = new Lazy<ProtectedPathSet>(build, LazyThreadSafetyMode.ExecutionAndPublication);
            lazy = Interlocked.CompareExchange(ref _protectedPaths, created, null) ?? created;
        }

        return lazy.Value;
    }

    /// <summary>Normalized quarantine folders of the settings snapshot; recomputed when the snapshot reference changes (AC-23).</summary>
    public QuarantineFolders GetQuarantineFolders(AppSettings snapshot, Func<AppSettings, QuarantineFolders> build)
    {
        var entry = Volatile.Read(ref _quarantine);
        if (entry is not null && ReferenceEquals(entry.Snapshot, snapshot))
        {
            return entry.Folders;
        }

        var folders = build(snapshot);
        Volatile.Write(ref _quarantine, new QuarantineEntry(snapshot, folders));
        return folders;
    }

    private sealed record QuarantineEntry(AppSettings Snapshot, QuarantineFolders Folders);
}
