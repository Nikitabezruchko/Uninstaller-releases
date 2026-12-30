using System.Collections.Concurrent;
using System.Collections.Immutable;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Settings;

namespace Uninstaller.Core.Scanning;

/// <summary>Input and read diagnostics shared by the providers of one scan.</summary>
public sealed class ScanContext
{
    private readonly ConcurrentDictionary<FindingGroup, byte> _partiallyCheckedGroups = new();

    public ScanContext(RemovalTargets targets, IReadOnlyList<RemovalTarget> scannedTargets, ForeignInstallIndex? index, CatalogSnapshot catalog, AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(scannedTargets);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(settings);
        Targets = targets;
        ScannedTargets = [.. scannedTargets];
        Index = index;
        Catalog = catalog;
        Settings = settings;
        Safety = new SafetyContext { Index = index };
    }

    public RemovalTargets Targets { get; }

    /// <summary>Targets to search for: <see cref="Targets"/> without the additional ones excluded by S-15.</summary>
    public IReadOnlyList<RemovalTarget> ScannedTargets { get; }

    /// <summary>null when the index could not be built (every path is then rejected by S-05).</summary>
    public ForeignInstallIndex? Index { get; }

    public CatalogSnapshot Catalog { get; }

    public AppSettings Settings { get; }

    /// <summary>The guard context of this scan: every candidate is judged with it. A provider takes from it only the data S-09 needs as
    /// well, so that one search reads them once; another scan and the removal have their own (S-14).</summary>
    internal SafetyContext Safety { get; }

    internal IEnumerable<FindingGroup> PartiallyCheckedGroups => _partiallyCheckedGroups.Keys;

    internal void ReportReadFailure(FindingGroup group, SystemIoException error)
    {
        if (error.Kind != IoErrorKind.NotFound)
        {
            _partiallyCheckedGroups.TryAdd(group, 0);
        }
    }
}

/// <summary>Input of one scan (FR-1).</summary>
public sealed record ScanRequest(RemovalTargets Targets, ForeignInstallIndex? Index, CatalogSnapshot Catalog);

/// <summary>FR-1.</summary>
public enum ScanStatus
{
    Completed,

    /// <summary>A provider failed, a search location could not be read, or there is no index.</summary>
    Incomplete,

    /// <summary>No findings are returned (FR-11).</summary>
    Cancelled,

    /// <summary>S-15: the primary target is a system component or a runtime — no provider was called.</summary>
    NotRunSystemComponent,
}

/// <summary>FR-13.</summary>
public enum ScanStage
{
    Providers,
    SafetyCheck,
    BuildingResult,

    /// <summary>F-082 S-10: the contents of folder / key findings are inspected.</summary>
    InspectingContents,
    Completed,
}

public sealed record ScanProgress(int TotalProviders, int CompletedProviders, ScanStage Stage, int FoundSoFar);

/// <summary>Counts by confidence over all findings, nested ones included.</summary>
public sealed record ScanSummary(int High, int Medium, int Low)
{
    public static ScanSummary Empty { get; } = new(0, 0, 0);
}

/// <summary>Result of one scan (FR-1). <see cref="Findings"/> — the top level; empty when Cancelled or NotRunSystemComponent.</summary>
public sealed record ScanResult(
    ScanStatus Status,
    ImmutableArray<Finding> Findings,
    ImmutableArray<FindingGroup> UncheckedGroups,
    ImmutableArray<string> FailedProviders,
    ImmutableArray<RemovalTarget> ExcludedTargets,
    bool IndexMissing,
    ScanSummary Summary);

/// <summary>ADR-002 p.3: at most min(processors, 8) providers and guard checks at a time (FR-4).</summary>
public sealed record ScanOptions(int ProcessorCount)
{
    public int MaxParallelism => Math.Clamp(ProcessorCount, 1, 8);

    public static ScanOptions Default { get; } = new(Environment.ProcessorCount);
}
