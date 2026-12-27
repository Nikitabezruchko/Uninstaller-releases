namespace Uninstaller.Core.Quarantine;

public sealed partial class QuarantineSession
{
    /// <summary>
    /// F-051: one task into the quarantine (copy → delete). Called by the removal handler of tasks after F-049's <c>Recheck</c>;
    /// <paramref name="validate"/> repeats the ownership checks on every fresh read (S-03, S-05, S-06, S-14).
    /// Once started, the item runs to its outcome (indivisible, S-14); cancellation applies between items.
    /// </summary>
    internal Task<TaskQuarantineResult> QuarantineTaskChecked(
        Abstractions.ITaskScheduler tasks, string path, Func<Abstractions.ScheduledTaskDetails, string?> validate)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(validate);
        return TaskQuarantine.RunAsync(this, tasks, Files, path, validate);
    }
}
