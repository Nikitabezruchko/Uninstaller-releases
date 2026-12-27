using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Quarantine;

/// <summary>
/// F-051 FR-5 (after <c>ServiceRestore</c>): before the FIRST write the store, the copy and its match with the intent (kind, slot,
/// path, size), the safety of the destination (the guard's Recheck in the restore context, S-03, S-05/S-06 on the fresh index, S-13) and
/// of every program the task starts are checked; a busy name → conflict, a missing original folder → nothing is created. Only CREATING
/// (no replace, no folder), never running; then the result is read and compared. A partial failure is reported and NOT undone by
/// deleting (S-12). THE ONLY caller of ITaskScheduler.RegisterAsync (architecture test).
/// </summary>
internal static class TaskRestore
{
    public static async Task<RestoreOutcome> ExecuteAsync(RestoreAction action, ITaskScheduler tasks)
    {
        var item = action.Item;
        var store = action.Store ?? throw new ArgumentException("A restore action is created by RestoreExecutor only.", nameof(action));
        if (!IsOurItem(item, store))
        {
            return new(RestoreStatus.Corrupt, "InvalidMetadata");
        }

        TaskCopy? copy;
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

        if (!copy.Path.Equals(item.Source, StringComparison.OrdinalIgnoreCase))
        {
            return new(RestoreStatus.Corrupt, "InvalidMetadata"); // the copy is not the task of the intent
        }

        if (TaskLocations.IsWindowsTaskPath(copy.Path))
        {
            return new(RestoreStatus.Rejected, "WindowsTask", Rule: SafetyRuleId.S03);
        }

        // A copy that could not be recreated as it was (a password, a registration trigger that would start the actions) is never created.
        if (TaskQuarantine.RestoreRefusal(copy.Xml, copy.SecurityDescriptor is null) is not null)
        {
            return new(RestoreStatus.Rejected, "CannotRestoreFully", Rule: SafetyRuleId.S12);
        }

        var verdict = store.Guard.Recheck(new ScheduledTaskTarget(copy.Path), action.Context);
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
            if (await tasks.GetTaskDetailsAsync(copy.Path, CancellationToken.None).ConfigureAwait(false) is not null)
            {
                return new(RestoreStatus.Conflict, "NameTaken");
            }

            switch (await tasks.RegisterAsync(copy.Path, copy.Xml, copy.SecurityDescriptor, CancellationToken.None).ConfigureAwait(false))
            {
                case TaskRegisterResult.FolderMissing:
                    return new(RestoreStatus.Failed, "FolderMissing"); // nothing was created
                case TaskRegisterResult.AlreadyExists:
                    return new(RestoreStatus.Conflict, "NameTaken");
                default:
                    break;
            }

            var actual = await tasks.GetTaskDetailsAsync(copy.Path, CancellationToken.None).ConfigureAwait(false);
            if (actual is null)
            {
                return new(RestoreStatus.Failed, "CreateNotConfirmed");
            }

            var differences = TaskBackup.Differences(copy, actual);
            if (differences.Count > 0)
            {
                store.Logger.LogError("Partial task restore of {Path}: differs: {Remaining}", copy.Path, string.Join(", ", differences));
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
            return new(RestoreStatus.Failed, e.Kind.ToString());
        }
    }

    /// <summary>The item is exactly what F-051 writes: kind, a tasks slot, the part on the system volume, a path.</summary>
    internal static bool IsOurItem(QuarantineItem item, QuarantineStore store) => IsOurItem(item, store.Environment);

    internal static bool IsOurItem(QuarantineItem item, ISystemEnvironment environment) =>
        item.Kind == QuarantineItemKind.ScheduledTask && item.Slot is { } slot && QuarantineLayout.IsValidSlot(slot)
        && slot.StartsWith(QuarantineLayout.SlotFolder(QuarantineSlotKind.Tasks) + "\\", StringComparison.Ordinal)
        && item.ValueName is null && !string.IsNullOrWhiteSpace(item.Source) && ServiceRestore.IsOnSystemVolume(item.RootPath, environment);

    /// <summary>The copy in the slot if it reads as exactly what was written (size, schema); null otherwise.</summary>
    internal static TaskCopy? ReadCopy(QuarantineItem item, string slotPath, IFileSystem files)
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

        return content.LongLength != item.SizeBytes ? null : TaskBackup.Decode(content);
    }

    /// <summary>S-03, S-13, S-05/S-06 for the exe and every path of every action in the context of the restore; no list of programs — no write.</summary>
    private static RestoreOutcome? PathRejection(TaskCopy copy, RestoreAction action, QuarantineStore store)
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

            var references = new List<NormalizedPath>();
            foreach (var taskAction in TaskXml.Parse(copy.Xml)!.Actions)
            {
                if (TaskLocations.ExeOf(taskAction, normalizer) is not { } exe)
                {
                    return new(RestoreStatus.Rejected, "InvalidCommand", Rule: SafetyRuleId.S19);
                }

                if (exe.IsSameOrDescendantOf(windows.Value))
                {
                    return new(RestoreStatus.Rejected, "WindowsPath", Rule: SafetyRuleId.S03);
                }

                // The exe must be there as a plain file (a restored program comes first, order 10): no link, no directory.
                if (store.Files.GetQuarantineSource(exe.Value) is not { IsDirectory: false, IsReparsePoint: false })
                {
                    return new(RestoreStatus.Rejected, "ExecutableMissing", Rule: SafetyRuleId.S13);
                }

                references.Add(exe);
                references.AddRange(TaskLocations.ArgumentPathsOf(taskAction, normalizer));
            }

            if (references.Any(p => index.GetOwners(p).Programs.Any(o => o.Target is null)))
            {
                return new(RestoreStatus.Rejected, "ForeignPath", Rule: SafetyRuleId.S05);
            }

            // S-06, as at the removal: a program of the list (not of this record) that claims an exe or a path of the arguments blocks.
            return new OwnershipResolver(index, []).FindConflicts(new ScheduledTaskTarget(copy.Path), Confidence.High, references).IsEmpty
                ? null
                : new(RestoreStatus.Rejected, "ForeignPath", Rule: SafetyRuleId.S05);
        }
        catch (SystemIoException)
        {
            return new(RestoreStatus.Rejected, "CheckFailed", Rule: SafetyRuleId.S13);
        }
    }
}
