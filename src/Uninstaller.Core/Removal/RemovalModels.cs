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
}

/// <summary>PendingReboot (F-053): a busy file was asked to move into quarantine at the next boot; its bytes are not "moved" yet.
/// DeletedPermanently (F-055): a file object was deleted without quarantine with the file quarantine switched off (MovedBytes = deleted bytes).</summary>
public enum RemovalStatus { Quarantined, Skipped, AlreadyAbsent, Failed, NotExecuted, PendingReboot, DeletedPermanently }
/// <param name="Erasing">P-77: the items moved by this run are being erased; <paramref name="Current"/> and
/// <paramref name="Total"/> count quarantine items, <paramref name="Target"/> is only the last one processed.</param>
/// <param name="ItemsDone">Elements done inside the finding <paramref name="Target"/> that is removed element by element;
/// <paramref name="ItemsTotal"/> 0 — no such finding.</param>
public sealed record RemovalProgress(int Current, int Total, FindingTarget Target, bool Erasing = false, int ItemsDone = 0, int ItemsTotal = 0);

public sealed record RemovalItemResult(Finding Finding, RemovalStatus Status,
    string? ReasonCode = null, long MovedBytes = 0, int Moved = 0, int Remaining = 0, string? Detail = null)
{
    /// <summary>BUG-049-01: "Stop" came inside this finding - a part of it was moved, the rest is untouched.</summary>
    public const string StoppedPartly = "StoppedPartly";

    /// <summary>S-10: a folder changed during its move and could not be put back: all of it is in quarantine.</summary>
    public const string ChangedDuringMove = "ChangedDuringMove";

    /// <summary>"Stop" came inside this finding, before it was finished.</summary>
    public bool Interrupted { get; init; }

    /// <summary>An interrupted finding of which some files wait for the reboot.</summary>
    public bool AwaitsReboot { get; init; }

    /// <summary>A failure that is one: a finding cut short by "Stop" with a part moved is not.</summary>
    public bool IsError => Status == RemovalStatus.Failed && ReasonCode != StoppedPartly;
}

public sealed record RemovalTotals(IReadOnlyDictionary<RemovalStatus, int> Counts, long MovedBytes);

public sealed record RemovalSummary(IReadOnlyList<RemovalItemResult> Items, RemovalTotals Total,
    IReadOnlyDictionary<RemovalTarget, RemovalTotals> ByTarget, bool Cancelled,
    string? FailureCode = null, int KeptInQuarantine = 0, int ErasedAfterReboot = 0, long ErasedBytes = 0)
{
    /// <summary>P-77, F-076: the erasure counters of every target; empty when nothing was erased.</summary>
    public IReadOnlyDictionary<RemovalTarget, ErasureTotals> Erasure { get; init; } = System.Collections.Immutable.ImmutableDictionary<RemovalTarget, ErasureTotals>.Empty;

    /// <summary>BUG-077-01: the size of what stayed in quarantine although the quarantine is switched off.</summary>
    public long KeptBytes => Erasure.Values.Sum(e => e.KeptBytes);

    /// <summary>BUG-077-01: the quarantine operations of this run that still hold something.</summary>
    public IReadOnlyList<Guid> KeptOperations => [.. Erasure.Values.Where(e => e.Kept > 0 && e.Operation is not null).Select(e => e.Operation!.Value)];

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
        var unfinished = items.Any(i => i.Status == RemovalStatus.NotExecuted || i.Interrupted);
        var broken = unfinished || items.Any(i => i.Status == RemovalStatus.Failed);
        return new(items, RemovalExecutor.Totals(items), ByTarget.Where(p => owner(p.Key)).ToDictionary(), Cancelled && unfinished,
            broken ? FailureCode : null, erasure.Values.Sum(e => e.Kept), erasure.Values.Sum(e => e.AfterReboot), erasure.Values.Sum(e => e.ErasedBytes))
        {
            Erasure = erasure,
        };
    }
}

/// <summary>P-77: what the erasure left of one target (see <see cref="RemovalSummary"/>).</summary>
public readonly record struct ErasureTotals(int Kept, int AfterReboot, long ErasedBytes, long KeptBytes = 0, Guid? Operation = null);

public sealed record RemovalAction(Finding Finding, FindingTarget Target, FileObjectIdentity? Identity,
    QuarantineItemKind Kind, long SizeBytes)
{
    internal Func<bool>? ValidateTree { get; init; }

    /// <summary>BUG-049-03: a folder of %TEMP% (or a part of it) which goes as it is; if it cannot, its parts are tried.</summary>
    internal bool TempWhole { get; init; }

    /// <summary>BUG-049-03: the elements inside such a folder, for the progress and the numbers of a removal by parts.</summary>
    internal int Elements { get; init; }

    /// <summary>S-10: the same set once more after the move, by the path of the folder in quarantine.</summary>
    internal Func<string, bool>? ValidateMoved { get; init; }

    /// <summary>P-96: data kept with the quarantine items of this target (<see cref="Scanning.AppUserModelFolder.Mark"/>).</summary>
    internal IReadOnlyDictionary<string, string>? ItemData { get; init; }

    internal Func<RegistrySnapshot, bool>? ValidateSnapshot { get; init; }

    /// <summary>F-050: the fresh index of the run and the S-06 resolver — the handler of services repeats the ownership checks on every read.</summary>
    internal Scanning.ServiceChecks? Services { get; init; }
}

public sealed record RemovalOutcome(RemovalStatus Status, string? ReasonCode = null,
    long MovedBytes = 0, int Moved = 0, int Remaining = 0, bool StopOperation = false, string? Detail = null)
{
    public bool Interrupted { get; init; }

    public bool AwaitsReboot { get; init; }
}
