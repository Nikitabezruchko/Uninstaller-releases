using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Quarantine;

/// <summary>
/// F-052 FR-5 (after <c>TaskRestore</c>): before the FIRST write the store, the copy and its match with the intent (kind, slot, name,
/// size), the safety of the destination (the guard's Recheck in the restore context, S-03, S-05/S-06 on the fresh index, S-13) and of the
/// program the rule names are checked; a name that any rule carries (any store, enabled or not, unreadable) → conflict, nothing is created.
/// Only CREATING one rule (never replacing, merging or widening), never touching the general settings; then the result is read and compared.
/// A partial failure is reported and NOT undone by deleting (S-12). THE ONLY caller of IFirewall.AddAsync (architecture test).
/// </summary>
internal static class FirewallRestore
{
    public static async Task<RestoreOutcome> ExecuteAsync(RestoreAction action, IFirewall firewall)
    {
        var item = action.Item;
        var store = action.Store ?? throw new ArgumentException("A restore action is created by RestoreExecutor only.", nameof(action));
        if (!IsOurItem(item, store))
        {
            return new(RestoreStatus.Corrupt, "InvalidMetadata");
        }

        FirewallRuleData? copy;
        try
        {
            var slot = QuarantineLayout.Join(QuarantineLayout.RecordFolderOf(item.ManifestPath), item.Slot!);
            if (store.Files.GetQuarantineSource(slot) is null)
            {
                return new(RestoreStatus.Missing, "MissingSlot");
            }

            copy = ReadCopy(item, slot, store.Files);
        }
        catch (SystemIoException e) when (e.Kind is IoErrorKind.LinkInPath or IoErrorKind.WrongEntryType)
        {
            return new(RestoreStatus.Corrupt, "UnsafeSlot");
        }
        catch (SystemIoException)
        {
            return new(RestoreStatus.Corrupt, "InvalidExport");
        }

        if (copy is null)
        {
            return new(RestoreStatus.Corrupt, "InvalidExport");
        }

        if (!string.Equals(copy.Name, item.Source, StringComparison.Ordinal))
        {
            return new(RestoreStatus.Corrupt, "InvalidMetadata"); // the copy is not the rule of the intent
        }

        // A copy that could not be recreated as it was (a package, authorized users, an unplain name) is never created.
        if (FirewallBackup.RestoreRefusal(copy, []) is not null)
        {
            return new(RestoreStatus.Rejected, "CannotRestoreFully", Rule: SafetyRuleId.S12);
        }

        var verdict = store.Guard.Recheck(new FirewallRuleTarget(copy.Name), action.Context);
        if (!verdict.IsAllowed)
        {
            return new(RestoreStatus.Rejected, verdict.Reason.ToString(), Rule: verdict.Rule ?? SafetyRuleId.S19);
        }

        if (PathRejection(copy, action, store) is { } unsafePath)
        {
            return unsafePath;
        }

        var added = false;
        try
        {
            // A name is free only if NO rule carries it (also policy, disabled, unreadable ones) and every name can be read.
            var rules = await firewall.GetRulesAsync(CancellationToken.None).ConfigureAwait(false);
            if (!FirewallLocations.AllNamesKnown(rules))
            {
                return new(RestoreStatus.Failed, "CheckFailed");
            }

            if (rules.Any(r => FirewallLocations.SameName(r.Name, copy.Name)))
            {
                return new(RestoreStatus.Conflict, "NameTaken");
            }

            var addResult = await firewall.AddAsync(copy, CancellationToken.None).ConfigureAwait(false);
            added = addResult == FirewallAddResult.Created;
            if (addResult == FirewallAddResult.AlreadyExists)
            {
                return new(RestoreStatus.Conflict, "NameTaken");
            }

            var actual = await firewall.GetRuleDetailsAsync(copy.Name, CancellationToken.None).ConfigureAwait(false);
            if (actual.Matches == 0)
            {
                return new(RestoreStatus.Partial, "CreateNotConfirmed", Details: ["CreateNotConfirmed"]); // Add said "created": never reported as a plain failure
            }

            var differences = actual is { Matches: 1, Details: { } created }
                ? [.. FirewallBackup.Differences(copy, created.Data), .. created.Unreadable.Select(u => "Unreadable:" + u)]
                : (IReadOnlyList<string>)["Duplicate"];
            if (differences.Count > 0)
            {
                store.Logger.LogError("Partial firewall rule restore of {Name}: differs: {Remaining}", copy.Name, string.Join(", ", differences));
            }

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
            // After a created rule a failed read-back is a partial result (the rule exists), never a plain failure; no rollback by deleting.
            return added
                ? new(RestoreStatus.Partial, "CreateNotConfirmed", Details: ["CreateNotConfirmed"])
                : new(RestoreStatus.Failed, e.Kind.ToString());
        }
    }

    /// <summary>The item is exactly what F-052 writes: kind, a firewall slot, the part on the system volume, a name.</summary>
    internal static bool IsOurItem(QuarantineItem item, QuarantineStore store) => IsOurItem(item, store.Environment);

    internal static bool IsOurItem(QuarantineItem item, ISystemEnvironment environment) =>
        item.Kind == QuarantineItemKind.FirewallRule && item.Slot is { } slot && QuarantineLayout.IsValidSlot(slot)
        && slot.StartsWith(QuarantineLayout.SlotFolder(QuarantineSlotKind.Firewall) + "\\", StringComparison.Ordinal)
        && item.ValueName is null && !string.IsNullOrWhiteSpace(item.Source) && ServiceRestore.IsOnSystemVolume(item.RootPath, environment);

    /// <summary>The copy in the slot if it reads as exactly what was written (size, schema); null otherwise.</summary>
    internal static FirewallRuleData? ReadCopy(QuarantineItem item, string slotPath, IFileSystem files)
    {
        if (files.GetQuarantineSource(slotPath) is not { IsReparsePoint: false, IsDirectory: false })
        {
            return null;
        }

        byte[] content;
        try
        {
            content = files.ReadAllBytes(slotPath);
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
        {
            return null;
        }

        return content.LongLength != item.SizeBytes ? null : FirewallBackup.Decode(content);
    }

    /// <summary>S-03, S-13, S-05/S-06 for the program of the rule in the context of the restore; no list of programs — no write.</summary>
    private static RestoreOutcome? PathRejection(FirewallRuleData copy, RestoreAction action, QuarantineStore store)
    {
        if (action.Context.Index is not { } index)
        {
            return new(RestoreStatus.Rejected, "ProgramListUnavailable", Rule: SafetyRuleId.S05);
        }

        try
        {
            var normalizer = new PathNormalizer(store.Environment, store.Files);
            if (store.Environment.GetKnownFolder(KnownFolder.Windows) is not { } folder
                || normalizer.Normalize(folder, PathInputKind.Literal) is not { IsSuccess: true } windows)
            {
                return new(RestoreStatus.Rejected, "CheckFailed", Rule: SafetyRuleId.S03);
            }

            if (FirewallLocations.ExeOf(copy.ApplicationName, normalizer) is not { } exe)
            {
                return new(RestoreStatus.Rejected, "InvalidCommand", Rule: SafetyRuleId.S19);
            }

            if (exe.IsSameOrDescendantOf(windows.Value))
            {
                return new(RestoreStatus.Rejected, "WindowsPath", Rule: SafetyRuleId.S03);
            }

            // As at the removal (S-13): no link in the path, nothing that is not a plain file there. A MISSING program is fine: the typical
            // leftover is a rule whose program the native uninstaller deleted, and a rule starts nothing.
            if (!ScanChecks.LinkFree(store.Files, exe, store.Logger, "firewall") || !ScanChecks.TargetUsable(store.Files, exe, store.Logger, "firewall"))
            {
                return new(RestoreStatus.Rejected, "ExecutableMissing", Rule: SafetyRuleId.S13);
            }

            if (index.GetOwners(exe).Programs.Any(o => o.Target is null))
            {
                return new(RestoreStatus.Rejected, "ForeignPath", Rule: SafetyRuleId.S05);
            }

            // S-06, as at the removal: a program of the list (not of this record) that claims the exe blocks.
            return new OwnershipResolver(index, []).FindConflicts(new FirewallRuleTarget(copy.Name), Confidence.High, [exe]).IsEmpty
                ? null
                : new(RestoreStatus.Rejected, "ForeignPath", Rule: SafetyRuleId.S05);
        }
        catch (SystemIoException)
        {
            return new(RestoreStatus.Rejected, "CheckFailed", Rule: SafetyRuleId.S13);
        }
    }
}
