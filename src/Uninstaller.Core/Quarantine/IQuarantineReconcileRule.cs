using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Quarantine;

/// <summary>
/// FR-18: how to find the outcome of an interrupted item of one kind. Registered in DI by the feature of the target kind
/// (F-039, F-040, F-053, F-050–F-052); the file-system rule is built in.
/// </summary>
public interface IQuarantineReconcileRule
{
    bool AppliesTo(QuarantineItem item);

    /// <summary>Checks only, never moves or deletes. Null = leave as is.</summary>
    (QuarantineOutcome Outcome, string? ReasonCode)? Reconcile(QuarantineItem item, IFileSystem files);
}
