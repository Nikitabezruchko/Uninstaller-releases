using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Quarantine;

public enum TaskQuarantineStatus
{
    /// <summary>The copy is verified and the task is gone.</summary>
    Quarantined,

    /// <summary>The task does not exist (nothing was written).</summary>
    Absent,

    /// <summary>Refused before the first write; <see cref="TaskQuarantineResult.Reason"/> is the code.</summary>
    Refused,

    /// <summary>Not removed (the outcome Failed is in the manifest unless <see cref="TaskQuarantineResult.StopOperation"/>).</summary>
    Failed,
}

/// <param name="StopOperation">The manifest could not be written: the whole operation stops.</param>
public sealed record TaskQuarantineResult(TaskQuarantineStatus Status, string? Reason = null, bool StopOperation = false);

/// <summary>
/// F-051 (like <c>ServiceQuarantine</c>, without a stop): one task into the quarantine — read → eligibility and ownership checks →
/// Planned → copy in tasks\&lt;n&gt;.xml written and read back → read again (byte-equal to the copy, checks again) → delete → read →
/// outcome. Everything before Planned only reads. THE ONLY caller of ITaskScheduler.DeleteAsync (architecture test): it runs only
/// after a flushed Planned and a verified copy (S-12, S-14). The mode of the operation is never looked at (FR-2: no copy, no change,
/// also in the F-055 mode). Only the task itself goes: never its folder, never a running task. Once started, the item runs to its outcome.
/// </summary>
internal static class TaskQuarantine
{
    /// <param name="validate">The ownership checks on a FRESH read (S-03, S-05, S-06, S-14); null = still ours, else the reason code.</param>
    public static async Task<TaskQuarantineResult> RunAsync(
        QuarantineSession session, ITaskScheduler tasks, IFileSystem files, string path, Func<ScheduledTaskDetails, string?> validate)
    {
        // 1. Read and check (FR-1, FR-3): reads only.
        ScheduledTaskDetails? first;
        try
        {
            first = await tasks.GetTaskDetailsAsync(path, CancellationToken.None).ConfigureAwait(false);
            if (first is null)
            {
                return new(TaskQuarantineStatus.Absent);
            }

            if (Refusal(first, path, validate) is { } refusal)
            {
                return new(TaskQuarantineStatus.Refused, refusal);
            }
        }
        catch (SystemIoException e)
        {
            return e.Kind == IoErrorKind.AccessDenied
                ? new(TaskQuarantineStatus.Failed, "AccessDenied")
                : new(TaskQuarantineStatus.Refused, "CheckFailed");
        }

        // 2. Planned (FR-2), flushed, on the system volume; the copy in memory.
        var bytes = TaskBackup.Encode(first);
        var plan = session.Plan(new QuarantinePlanRequest(QuarantineItemKind.ScheduledTask, first.Definition.Path, QuarantineSlotKind.Tasks, bytes.Length)
        {
            Data = new Dictionary<string, string> { ["schema"] = TaskBackup.Schema.ToString(System.Globalization.CultureInfo.InvariantCulture) },
        });
        if (plan.Item is not { } item)
        {
            var failure = plan.Failure!;
            return failure.Kind == QuarantineFailureKind.ManifestWriteFailed
                ? new(TaskQuarantineStatus.Failed, "ManifestWriteFailed", StopOperation: true)
                : new(TaskQuarantineStatus.Failed, "QuarantineUnavailable");
        }

        // 3. The slot, then read back and compare (FR-2): no reliable copy — the task is not touched.
        try
        {
            files.WriteAllBytesAtomic(item.SlotPath!, bytes);
        }
        catch (SystemIoException e)
        {
            return Finish(session, item, QuarantineReasons.WithKind(QuarantineReasons.TaskBackupWriteFailed, e.Kind), "BackupFailed");
        }

        if (!Verify(files, item.SlotPath!, first))
        {
            return Finish(session, item, QuarantineReasons.TaskBackupVerificationFailed, "BackupFailed");
        }

        // 4. The same checks again right before the deletion (FR-1, FR-3): the object must be exactly the copied one.
        try
        {
            var current = await tasks.GetTaskDetailsAsync(path, CancellationToken.None).ConfigureAwait(false);
            if (current is null)
            {
                // Gone while we worked, the copy is valid: "in quarantine" (FR-4 reading of the same situation).
                return Complete(session, item, QuarantineOutcome.Moved, null, TaskQuarantineStatus.Quarantined, null); // one outcome in the manifest and the result (S-18)
            }

            var code = !TaskBackup.Encode(current).AsSpan().SequenceEqual(bytes) ? "ObjectChanged" : Refusal(current, path, validate);
            if (code is not null)
            {
                return Finish(session, item, code, code);
            }
        }
        catch (SystemIoException)
        {
            return Finish(session, item, "CheckFailed", "CheckFailed");
        }

        // 5. The deletion — only here (S-12).
        try
        {
            await tasks.DeleteAsync(path, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SystemIoException e)
        {
            return Finish(session, item, QuarantineReasons.WithKind(QuarantineReasons.TaskDeleteFailed, e.Kind),
                e.Kind == IoErrorKind.AccessDenied ? "AccessDenied" : "DeleteFailed");
        }

        // 6. The outcome (FR-4): confirmed by reading.
        ScheduledTaskDetails? after;
        try
        {
            after = await tasks.GetTaskDetailsAsync(path, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SystemIoException)
        {
            // Cannot tell: no outcome line — the reconciliation at the next start reads the system and decides (FR-4).
            return new(TaskQuarantineStatus.Failed, "CheckFailed");
        }

        return after is null
            ? Complete(session, item, QuarantineOutcome.Moved, null, TaskQuarantineStatus.Quarantined, null)
            : Finish(session, item, QuarantineReasons.TaskStillPresent, "DeleteFailed");
    }

    /// <summary>Eligibility (FR-1, FR-3, AC-2) and the ownership checks on one read. Null = may go on.</summary>
    internal static string? Refusal(ScheduledTaskDetails details, string path, Func<ScheduledTaskDetails, string?> validate)
    {
        if (!details.Definition.Path.Equals(path, StringComparison.OrdinalIgnoreCase))
        {
            return "ObjectChanged";
        }

        if (TaskLocations.IsWindowsTaskPath(details.Definition.Path))
        {
            return "S-03"; // the tasks of Windows are never removed (O-1 of the review P-34)
        }

        if (details.Active)
        {
            return "TaskRunning"; // an active task is not stopped here (FR-3)
        }

        if (RestoreRefusal(details.Xml, details.Unrestorable.Count > 0 || !details.AccountResolved) is { } cannot)
        {
            return cannot;
        }

        // The XML that is copied and the definition that is checked must say the same (S-14): one read, one object.
        var actions = TaskXml.Parse(details.Xml)!.Actions;
        if (actions.Count != details.Definition.Actions.Count || actions.Where((a, i) =>
                !string.Equals(a.Path, details.Definition.Actions[i].Path, StringComparison.Ordinal)
                || !string.Equals(a.Arguments ?? string.Empty, details.Definition.Actions[i].Arguments ?? string.Empty, StringComparison.Ordinal)).Any())
        {
            return "ObjectChanged";
        }

        return validate(details);
    }

    /// <summary>
    /// "Can the task be created again exactly as it is?" (FR-3, FR-5): readable XML, only Exec actions, no password, no registration trigger
    /// (creating it would start its actions), the rights and the account captured. Null = yes, else the reason code.
    /// </summary>
    internal static string? RestoreRefusal(string? xml, bool incomplete)
    {
        var info = TaskXml.Parse(xml);
        return incomplete || info is null || !info.AllExec || info.Actions.Count == 0 || info.NeedsPassword || info.HasRegistrationTrigger || info.CatchUpTrigger
            ? "CannotRestoreFully"
            : null;
    }

    private static bool Verify(IFileSystem files, string slotPath, ScheduledTaskDetails expected)
    {
        try
        {
            return files.GetQuarantineSource(slotPath) is { IsReparsePoint: false, IsDirectory: false } && TaskBackup.Matches(files.ReadAllBytes(slotPath), expected);
        }
        catch (SystemIoException)
        {
            return false;
        }
    }

    private static TaskQuarantineResult Finish(QuarantineSession session, QuarantineItemHandle item, string manifestReason, string reason) =>
        Complete(session, item, QuarantineOutcome.Failed, manifestReason, TaskQuarantineStatus.Failed, reason);

    private static TaskQuarantineResult Complete(
        QuarantineSession session, QuarantineItemHandle item, QuarantineOutcome outcome, string? manifestReason,
        TaskQuarantineStatus status, string? reason)
    {
        // A refused Complete: the actual status is reported; the startup reconciliation writes the outcome.
        var failure = session.Complete(item, outcome, manifestReason);
        return new(status, status == TaskQuarantineStatus.Quarantined ? null : reason, failure is not null);
    }
}
