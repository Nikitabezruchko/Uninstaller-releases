using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Quarantine;

/// <summary>
/// F-050 FR-5, review P-18 О-2 (after <c>RegistryRestore</c>): before the FIRST write the store, the copy and its match with the
/// intent (kind, slot, name, size), the safety of the destination (the guard's Recheck in the restore context, S-03, S-05/S-06 on the
/// fresh index, S-13) and of every path of the command are checked; busy name → conflict. Only CREATING (no replace), never starting;
/// then the parameters are read and compared. A partial failure is reported and NOT undone by deleting (S-12).
/// THE ONLY caller of IServiceManager.CreateAsync (architecture test).
/// </summary>
internal static class ServiceRestore
{
    public static async Task<RestoreOutcome> ExecuteAsync(RestoreAction action, IServiceManager services)
    {
        var item = action.Item;
        var store = action.Store ?? throw new ArgumentException("A restore action is created by RestoreExecutor only.", nameof(action));
        if (SlotCopy.Open(item, QuarantineItemKind.Service, store, ServiceBackup.Decode, c => IsOfItem(c, item), out var copy) is { } unusable)
        {
            return unusable;
        }

        if (!ServiceTypes.IsPlainOwnProcess(copy.ServiceType) || copy.Unrestorable.Count > 0 || ServiceTypes.NeedsPassword(copy.Account) || copy.MarkedForDeletion)
        {
            return new(RestoreStatus.Rejected, "CannotRestoreFully", Rule: SafetyRuleId.S12);
        }

        var verdict = store.Guard.Recheck(new ServiceTarget(copy.Name), action.Context);
        if (!verdict.IsAllowed)
        {
            return new(RestoreStatus.Rejected, verdict.Reason.ToString(), Rule: verdict.Rule ?? SafetyRuleId.S19);
        }

        if (PathRejection(copy, action, store) is { } unsafePath)
        {
            return unsafePath;
        }

        try
        {
            if (await services.GetDetailsAsync(copy.Name, CancellationToken.None).ConfigureAwait(false) is not null)
            {
                return new(RestoreStatus.Conflict, "NameTaken");
            }

            var created = await services.CreateAsync(copy with { State = ServiceRunState.Stopped }, CancellationToken.None).ConfigureAwait(false);
            if (created.NotApplied.Count > 0)
            {
                store.Logger.LogError("Partial service restore of {Name}: not applied: {Remaining}", copy.Name, string.Join(", ", created.NotApplied));
                return new(RestoreStatus.Partial, "SettingsNotApplied", Details: created.NotApplied);
            }

            var actual = await services.GetDetailsAsync(copy.Name, CancellationToken.None).ConfigureAwait(false);
            if (actual is null)
            {
                return new(RestoreStatus.Failed, "CreateNotConfirmed");
            }

            var differences = ServiceBackup.Differences(copy, actual);
            return differences.Count == 0
                ? new(RestoreStatus.Restored, ActualPath: item.Source)
                : new(RestoreStatus.Partial, "SettingsDiffer", Details: differences);
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.AlreadyExists)
        {
            return new(RestoreStatus.Conflict, "NameTaken");
        }
        catch (SystemIoException e)
        {
            return new(RestoreStatus.Failed, e.Kind.ToString());
        }
    }

    /// <summary>The copy is the service of the record.</summary>
    internal static bool IsOfItem(ServiceDetails copy, QuarantineItem item) => copy.Name.Equals(item.Source, StringComparison.OrdinalIgnoreCase);

    /// <summary>S-03, S-13, S-05/S-06 for the exe and every path of the command in the context of the restore; no list of programs — no write.</summary>
    private static RestoreOutcome? PathRejection(ServiceDetails copy, RestoreAction action, QuarantineStore store)
    {
        if (action.Context.Index is not { } index)
        {
            return new(RestoreStatus.Rejected, "ProgramListUnavailable", Rule: SafetyRuleId.S05);
        }

        try
        {
            var normalizer = new PathNormalizer(store.Environment, store.Files);
            if (ServiceLocations.ExeOf(copy.BinaryPath, normalizer) is not { } exe)
            {
                return new(RestoreStatus.Rejected, "InvalidCommand", Rule: SafetyRuleId.S19);
            }

            if (store.Environment.GetKnownFolder(KnownFolder.Windows) is not { } folder
                || normalizer.Normalize(folder, PathInputKind.Literal) is not { IsSuccess: true } windows)
            {
                return new(RestoreStatus.Rejected, "CheckFailed", Rule: SafetyRuleId.S03);
            }

            if (exe.IsSameOrDescendantOf(windows.Value))
            {
                return new(RestoreStatus.Rejected, "WindowsPath", Rule: SafetyRuleId.S03);
            }

            // The exe must be there as a plain file (a restored program comes first, order 10): no link, no directory, and not replaced
            // by another program's file.
            if (store.Files.GetQuarantineSource(exe.Value) is not { IsDirectory: false, IsReparsePoint: false })
            {
                return new(RestoreStatus.Rejected, "ExecutableMissing", Rule: SafetyRuleId.S13);
            }

            IReadOnlyList<NormalizedPath> paths = [exe, .. ServiceLocations.ArgumentPathsOf(copy.BinaryPath, normalizer)];
            if (paths.Any(p => index.GetOwners(p).Programs.Any(o => o.Target is null)))
            {
                return new(RestoreStatus.Rejected, "ForeignPath", Rule: SafetyRuleId.S05);
            }

            // S-06, as at the removal: a program of the list (not of this record) that claims the exe or a path of the arguments blocks.
            return new OwnershipResolver(index, []).FindConflicts(new ServiceTarget(copy.Name), Confidence.High, paths).IsEmpty
                ? null
                : new(RestoreStatus.Rejected, "ForeignPath", Rule: SafetyRuleId.S05);
        }
        catch (SystemIoException)
        {
            return new(RestoreStatus.Rejected, "CheckFailed", Rule: SafetyRuleId.S13);
        }
    }
}
