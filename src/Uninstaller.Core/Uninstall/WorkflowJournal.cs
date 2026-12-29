using System.Globalization;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Uninstall;

/// <summary>F-054 FR-16 (S-18): the start and the end of a workflow. The uninstaller and the items are journaled by F-044 / F-049.</summary>
internal sealed class WorkflowJournal(IJournal journal, ILogger log)
{
    public Task<bool> StartedAsync(Guid workflowId, InstalledProgram program, bool forced = false) =>
        journal.TryWriteAsync(new JournalEntry(JournalActionKind.WorkflowStarted, JournalResult.Ok)
        {
            OperationId = workflowId,
            Program = program.ForJournal(),
            Data = forced
                ? new Dictionary<string, string> { ["mode"] = "forced", ["uninstaller"] = "skipped" }
                : new Dictionary<string, string> { ["mode"] = "full" },
        }, log);

    public Task<bool> FinishedAsync(Guid workflowId, InstalledProgram program, WorkflowEnd end, WorkflowStep? step, string? code, bool forced = false,
        RefusalSummary? refusal = null)
    {
        var data = new Dictionary<string, string> { ["end"] = end.ToString() };
        if (refusal is not null)
        {
            // S-18 / F-057 FR-11: the code of the refusal and that the application removed the program itself.
            data["refusal"] = refusal.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "StartFailed";
            data["removedByApplication"] = refusal.Removal is null ? "false" : "true";
        }

        if (forced)
        {
            // S-18 / F-057 FR-4: the end of a forced run never reads as an ordinary successful uninstall.
            data["mode"] = "forced";
            data["uninstaller"] = "skipped";
        }

        if (step is not null)
        {
            data["step"] = step.Id;
        }

        if (code is not null)
        {
            data["code"] = code;
        }

        var result = end switch
        {
            WorkflowEnd.Completed => JournalResult.Ok,
            WorkflowEnd.FinishedByUser or WorkflowEnd.Cancelled or WorkflowEnd.StoppedByStep => JournalResult.Cancelled,
            _ => JournalResult.Error,
        };
        return journal.TryWriteAsync(new JournalEntry(JournalActionKind.WorkflowFinished, result)
        {
            OperationId = workflowId,
            Program = program.ForJournal(),
            Data = data,
        }, log);
    }
}
