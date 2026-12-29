using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Safety;

namespace Uninstaller.Core.Removal;

public enum FileConflictPolicy { Skip, KeepBoth }
[DisplayEnum]
public enum RestoreStatus { Restored, Renamed, Conflict, Rejected, Unsupported,
    Unavailable, Corrupt, Missing, VolumeChanged, Partial, Failed }
public sealed record RestoreId(string ManifestPath, int Number);
public sealed record RestoreRequest(Guid OperationId, IReadOnlyCollection<RestoreId>? Selection = null,
    FileConflictPolicy Policy = FileConflictPolicy.Skip);
/// <param name="SetIsBack">P-106: a set of firewall rules of one name is all there again, though a rule differs from the copy.</param>
public sealed record RestoreOutcome(RestoreStatus Status, string? Reason = null, string? ActualPath = null,
    SafetyRuleId? Rule = null, IReadOnlyList<string>? Details = null,
    bool SetIsBack = false);
public sealed record RestoreItemResult(RestoreId Id, RestoreOutcome Outcome);
public sealed record RestoreProgress(int Completed, int Total);
public sealed record RestoreSummary(IReadOnlyList<RestoreItemResult> Items,
    IReadOnlyDictionary<RestoreStatus, int> Counts, bool Cancelled, string? RecordError = null);
public interface IRestoreExecutor
{
    Task<RestoreSummary> RestoreAsync(RestoreRequest request, IProgress<RestoreProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
public sealed record RestoreAction(QuarantineItem Item, FileConflictPolicy Policy, SafetyContext Context)
{
    /// <summary>Set by RestoreExecutor; handlers refuse an action without it (an action built outside Core).</summary>
    internal QuarantineStore? Store { get; init; }
}
public interface IRestoreHandler
{
    int RestoreOrder(QuarantineItem item);
    bool CanRestore(QuarantineItem item);
    Task<RestoreOutcome> RestoreAsync(RestoreAction action);
}
