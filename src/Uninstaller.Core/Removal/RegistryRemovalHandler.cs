using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Removal;

public sealed class RegistryRemovalHandler : IRemovalHandler, IRestoreHandler
{
    public bool CanRestore(QuarantineItem item) => item.Kind is QuarantineItemKind.RegistryKey or QuarantineItemKind.RegistryValue;

    // F-034 FR-4: a StartupApproved mark is restored before everything else (before its source, a file or a Run value).
    public int RestoreOrder(QuarantineItem item) =>
        item.Kind == QuarantineItemKind.RegistryKey ? 20 : StartupLocations.PairOf(item) is { IsMark: true } ? 5 : 30;

    public Task<RestoreOutcome> RestoreAsync(RestoreAction action) => Task.FromResult(RegistryRestore.Execute(action));

    /// <summary>F-036 FR-6: the exe or the Full root of the evidence is kept in the item, so a restore can confirm the ORIGINAL owner of the ProgID.</summary>
    private static Dictionary<string, string>? OwnerOf(Finding finding)
    {
        var proof = finding.Evidence.FirstOrDefault(e => e.Kind == EvidenceKind.AssociationHandler && e.Program == finding.Owner.Program);
        if (proof is null)
        {
            return null;
        }

        Dictionary<string, string>? owner = proof.Data.TryGetValue(EvidenceDataKeys.Exe, out var exe) ? new() { [AssociationLocations.OwnerExeKey] = exe }
            : proof.Data.TryGetValue(EvidenceDataKeys.Root, out var root) ? new() { [AssociationLocations.OwnerRootKey] = root } : null;
        if (owner is not null && proof.Data.ContainsKey(EvidenceDataKeys.RemovedProgId))
        {
            owner[AssociationLocations.RemovedProgIdKey] = "1";
        }

        return owner;
    }

    public bool CanHandle(FindingTarget target) => target is RegistryKeyTarget or RegistryValueTarget or AssociationResetTarget;

    public Task<RemovalOutcome> RemoveAsync(RemovalAction action, QuarantineSession session)
    {
        // F-036 FR-5: a reset quarantines exactly ONE value — the default value of the extension key; the key stays.
        var value = action.Target as RegistryValueTarget;
        var reset = action.Target as AssociationResetTarget;
        var key = value?.Key ?? reset?.ExtensionKey ?? ((RegistryKeyTarget)action.Target).Key;
        var result = session.QuarantineChecked(key, reset is null ? value?.ValueName : string.Empty,
            action.ValidateSnapshot ?? throw new ArgumentException("Registry snapshot required.", nameof(action)),
            reset is null ? null : OwnerOf(action.Finding));
        RemovalOutcome outcome = result.Status switch
        {
            RegistryQuarantineStatus.Quarantined => new(RemovalStatus.Quarantined, Moved: 1),
            RegistryQuarantineStatus.PartiallyDeleted => new(RemovalStatus.Failed, "PartiallyDeleted", Remaining: result.Remaining.Count),
            RegistryQuarantineStatus.SkippedRegistryLink => new(RemovalStatus.Skipped, "S-04"),
            _ when result.Error == RegistryQuarantineError.NotFound => new(RemovalStatus.AlreadyAbsent),
            _ when result.Error == RegistryQuarantineError.ObjectChanged => new(RemovalStatus.Skipped, "ObjectChanged"),
            _ when result.Error is RegistryQuarantineError.BackupWriteFailed or RegistryQuarantineError.BackupVerificationFailed
                or RegistryQuarantineError.UnrepresentableName => new(RemovalStatus.Failed, "BackupFailed"),
            _ when result.IoError == IoErrorKind.AccessDenied => new(RemovalStatus.Failed, "AccessDenied"),
            _ => new(RemovalStatus.Failed, result.Error?.ToString() ?? "RegistryFailed"),
        };
        return Task.FromResult(outcome with { StopOperation = result.StopOperation });
    }
}
