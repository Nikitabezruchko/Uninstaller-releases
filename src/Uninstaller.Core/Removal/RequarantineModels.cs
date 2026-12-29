namespace Uninstaller.Core.Removal;

/// <summary>P-94 ("remove again"): the restored items of one record - all of them or the selection.</summary>
public sealed record RequarantineRequest(Guid OperationId, IReadOnlyCollection<RestoreId>? Selection = null);

/// <param name="Status">Quarantined, Skipped, AlreadyAbsent, Failed or NotExecuted.</param>
/// <param name="Reason">Why it was not moved (a code, localized by the UI).</param>
public sealed record RequarantineItemResult(RestoreId Id, RemovalStatus Status, string? Reason = null);

/// <param name="Items">One entry per requested item that was looked at.</param>
/// <param name="FailureCode">Why nothing (or nothing more) was done with the record, or null.</param>
public sealed record RequarantineSummary(IReadOnlyList<RequarantineItemResult> Items, bool Cancelled, string? FailureCode = null);

public interface IRequarantineExecutor
{
    /// <summary>Returns restored objects to quarantine as a new operation, with the checks of a removal (S-14). Never deletes
    /// for good, whatever the settings say.</summary>
    Task<RequarantineSummary> RunAsync(RequarantineRequest request, IProgress<RestoreProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
