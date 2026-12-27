using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Removal;

/// <summary>
/// F-051: removal and restore of a scheduled task. Removal: the ownership checks run on every fresh read (S-03, S-05, S-06, S-14, through
/// <see cref="TaskLocations.Check"/> on the index of the run — the only line of S-14 for tasks, the guard does not look at the exe);
/// the quarantine copies the XML and the rights, then deletes ONLY the task. Restore (F-040, order 50): see <see cref="TaskRestore"/>.
/// </summary>
public sealed class TaskRemovalHandler(
    ITaskScheduler tasks, IFileSystem files, ISystemEnvironment environment, PathNormalizer normalizer,
    ILogger<TaskRemovalHandler> log) : IRemovalHandler, IRestoreHandler
{
    public bool CanHandle(FindingTarget target) => target is ScheduledTaskTarget;

    public bool CanRestore(QuarantineItem item) => item.Kind == QuarantineItemKind.ScheduledTask;

    // FR-5 of F-051: after files (10), registry keys (20) and values (30): the programs the task starts come back first.
    public int RestoreOrder(QuarantineItem item) => 50;

    public Task<RestoreOutcome> RestoreAsync(RestoreAction action) =>
        TaskRestore.ExecuteAsync(action, tasks);

    public async Task<RemovalOutcome> RemoveAsync(RemovalAction action, QuarantineSession session)
    {
        if (action.Target is not ScheduledTaskTarget target || action.Services is not { } checks)
        {
            return new(RemovalStatus.Skipped, "MissingSafetyData");
        }

        var result = await session.QuarantineTaskChecked(tasks, target.TaskPath,
            details => TaskLocations.Check(action.Finding, details.Definition, checks, files, environment, normalizer, log));
        RemovalOutcome outcome = result.Status switch
        {
            TaskQuarantineStatus.Quarantined => new(RemovalStatus.Quarantined, Moved: 1),
            TaskQuarantineStatus.Absent => new(RemovalStatus.AlreadyAbsent),
            TaskQuarantineStatus.Refused => new(RemovalStatus.Skipped, result.Reason ?? "CheckFailed"),
            _ => new(RemovalStatus.Failed, result.Reason ?? "TaskFailed"),
        };
        return outcome with { StopOperation = result.StopOperation };
    }
}
