namespace Uninstaller.Core.Abstractions;

/// <summary>Kind of one action of a scheduled task (TASK_ACTION_TYPE). Only <see cref="Exec"/> names a file; the rest prove nothing.</summary>
public enum TaskActionKind
{
    /// <summary>Starts a program (TASK_ACTION_EXEC).</summary>
    Exec,

    /// <summary>A COM handler (TASK_ACTION_COM_HANDLER): the code is behind a CLSID.</summary>
    ComHandler,

    /// <summary>Sends an e-mail (obsolete).</summary>
    Email,

    /// <summary>Shows a message (obsolete).</summary>
    Message,

    /// <summary>Anything else or unknown.</summary>
    Other,
}

/// <summary>One action of a task. Path, arguments and working folder of an <see cref="TaskActionKind.Exec"/> are raw (never expanded, never run).</summary>
public sealed record ScheduledTaskAction(TaskActionKind Kind, string? Path = null, string? Arguments = null, string? WorkingDirectory = null);

/// <summary>A task read in full: <see cref="Path"/> is the full path from the root ("\Vendor\Task"); the action list is complete.</summary>
public sealed record ScheduledTaskDefinition(string Path, bool Enabled, bool Hidden, IReadOnlyList<ScheduledTaskAction> Actions);

/// <summary>The result of the pass over all tasks: one task never fails the others (F-033 FR-4). Exactly one of the two is set.</summary>
public sealed record ScheduledTaskRead(string Path, ScheduledTaskDefinition? Definition, IoErrorKind? Error);

/// <summary>
/// F-051: ONE task read in full, from one handle: the definition for the ownership checks and the very same <see cref="Xml"/> and
/// <see cref="SecurityDescriptor"/> (SDDL: owner, group, DACL) for the copy, so what is checked is what is copied (S-14). No password is read.
/// </summary>
/// <param name="AccountResolved">The account the task runs as exists on this machine (false = "unavailable account", F-051 AC-2).</param>
/// <param name="Active">A queued or running instance exists.</param>
/// <param name="Unrestorable">Parts that could not be read or captured ("Unreadable:SecurityDescriptor", ...): the task is not removed.</param>
public sealed record ScheduledTaskDetails(
    ScheduledTaskDefinition Definition, string Xml, string? SecurityDescriptor, bool AccountResolved, bool Active, IReadOnlyList<string> Unrestorable);

public enum TaskDeleteResult
{
    Deleted,
    NotFound,
}

public enum TaskRegisterResult
{
    Created,

    /// <summary>The original folder does not exist: nothing is created (a folder is never made by a restore).</summary>
    FolderMissing,

    AlreadyExists,
}

/// <summary>
/// F-033: Task Scheduler (COM 2.0). A task or a folder that cannot be read is an entry with the error kind;
/// "cannot tell" for a single task is a <see cref="SystemIoException"/>; a failure of the whole pass is an exception too.
/// Cancellation throws <see cref="OperationCanceledException"/>. F-051 adds a full read of one task, deleting ONE task and creating
/// ONE task from a copy: nothing is ever started, stopped, enabled or disabled, and no folder is created or deleted.
/// </summary>
public interface ITaskScheduler
{
    /// <summary>Every task of every folder, including hidden and disabled ones, in ONE pass.</summary>
    Task<IReadOnlyList<ScheduledTaskRead>> GetTasksAsync(CancellationToken ct);

    /// <summary>ONE task by its full path; null when it no longer exists.</summary>
    Task<ScheduledTaskDefinition?> GetTaskAsync(string path, CancellationToken ct);

    /// <summary>F-051: ONE task in full; null when it no longer exists. "Cannot tell" is a <see cref="SystemIoException"/>.</summary>
    Task<ScheduledTaskDetails?> GetTaskDetailsAsync(string path, CancellationToken ct);

    /// <summary>F-051: deletes ONE task (never its folder, never anything else). Called by <c>TaskQuarantine</c> only, after a verified copy.</summary>
    Task<TaskDeleteResult> DeleteAsync(string path, CancellationToken ct);

    /// <summary>F-051: creates the task from the copy (create only, never replaces, never runs it). Called by <c>TaskRestore</c> only.</summary>
    Task<TaskRegisterResult> RegisterAsync(string path, string xml, string? securityDescriptor, CancellationToken ct);
}
