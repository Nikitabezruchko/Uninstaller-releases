using System.Collections.Immutable;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Quarantine;

namespace Uninstaller.Core.Removal;

/// <summary>F-055: <see cref="QuarantineMode.PermanentByUserChoice"/> runs only with a <see cref="Consent"/> of this very selection.</summary>
public sealed record RemovalPlan(RemovalTargets Targets, ImmutableArray<Finding> Selected,
    QuarantineMode Mode = QuarantineMode.Quarantine)
{
    public PermanentDeleteConsent? Consent { get; init; }

    /// <summary>F-056: the registry keys exactly as the user confirmed them. A key whose fresh snapshot differs is refused ("ObjectChanged"), not removed.</summary>
    internal IReadOnlyDictionary<Paths.RegistryPath, RegistrySnapshot>? ExpectedKeys { get; init; }
}

/// <summary>PendingReboot (F-053): a busy file was asked to move into quarantine at the next boot; its bytes are not "moved" yet.
/// DeletedPermanently (F-055): a file object was deleted without quarantine on the explicit choice of the user (MovedBytes = deleted bytes).</summary>
public enum RemovalStatus { Quarantined, Skipped, AlreadyAbsent, Failed, NotExecuted, PendingReboot, DeletedPermanently }
/// <param name="Erasing">P-77: the items moved by this run are being erased; <paramref name="Current"/> and
/// <paramref name="Total"/> count quarantine items, <paramref name="Target"/> is only the last one processed.</param>
public sealed record RemovalProgress(int Current, int Total, FindingTarget Target, bool Erasing = false);

public sealed record RemovalItemResult(Finding Finding, RemovalStatus Status,
    string? ReasonCode = null, long MovedBytes = 0, int Moved = 0, int Remaining = 0, string? Detail = null);

public sealed record RemovalTotals(IReadOnlyDictionary<RemovalStatus, int> Counts, long MovedBytes);

public sealed record RemovalSummary(IReadOnlyList<RemovalItemResult> Items, RemovalTotals Total,
    IReadOnlyDictionary<RemovalTarget, RemovalTotals> ByTarget, bool Cancelled,
    string? FailureCode = null, int KeptInQuarantine = 0, int ErasedAfterReboot = 0, long ErasedBytes = 0)
{
    /// <summary>P-77, F-076: the erasure counters of every target; empty when nothing was erased.</summary>
    public IReadOnlyDictionary<RemovalTarget, ErasureTotals> Erasure { get; init; } = System.Collections.Immutable.ImmutableDictionary<RemovalTarget, ErasureTotals>.Empty;

    /// <summary>F-076 FR-11: the part of the common removal that belongs to one program of the batch; null — nothing of it was chosen.
    /// The failure code and the cancellation go only to a part that has unfinished items.</summary>
    internal RemovalSummary? For(Func<RemovalTarget, bool> owner)
    {
        var items = Items.Where(i => owner(i.Finding.Owner)).ToArray();
        if (items.Length == 0)
        {
            return null;
        }

        var erasure = Erasure.Where(p => owner(p.Key)).ToDictionary();
        var unfinished = items.Any(i => i.Status == RemovalStatus.NotExecuted);
        var broken = unfinished || items.Any(i => i.Status == RemovalStatus.Failed);
        return new(items, RemovalExecutor.Totals(items), ByTarget.Where(p => owner(p.Key)).ToDictionary(), Cancelled && unfinished,
            broken ? FailureCode : null, erasure.Values.Sum(e => e.Kept), erasure.Values.Sum(e => e.AfterReboot), erasure.Values.Sum(e => e.ErasedBytes))
        {
            Erasure = erasure,
        };
    }
}

/// <summary>P-77: what the erasure left of one target (see <see cref="RemovalSummary"/>).</summary>
public readonly record struct ErasureTotals(int Kept, int AfterReboot, long ErasedBytes);

public sealed record RemovalAction(Finding Finding, FindingTarget Target, FileObjectIdentity? Identity,
    QuarantineItemKind Kind, long SizeBytes)
{
    internal Func<bool>? ValidateTree { get; init; }

    /// <summary>F-055: set only by the executor after the identity matched the one recorded with the consent.</summary>
    internal bool Permanent { get; init; }
    internal Func<RegistrySnapshot, bool>? ValidateSnapshot { get; init; }

    /// <summary>F-050: the fresh index of the run and the S-06 resolver — the handler of services repeats the ownership checks on every read.</summary>
    internal Scanning.ServiceChecks? Services { get; init; }
}

public sealed record RemovalOutcome(RemovalStatus Status, string? ReasonCode = null,
    long MovedBytes = 0, int Moved = 0, int Remaining = 0, bool StopOperation = false, string? Detail = null);
