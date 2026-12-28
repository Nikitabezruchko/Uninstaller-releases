using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Uninstaller.App.Screens.Quarantine;
using Uninstaller.App.Localization;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.App.Screens.Batch;

/// <summary>A program of the overall summary (F-076 FR-11). <see cref="Details"/> is the F-054 outcome in one line; <see cref="Operation"/> is the
/// workflow id of the journal and quarantine records of this program (restoring is per program, F-040).</summary>
public sealed record BatchSummaryRow(string Name, BatchItemStatus Status, string StatusText, string? Details, string? Operation);

/// <summary>F-076 FR-11: the overall result of the batch. Built once, no I/O. Counts only what exists: a program that did not run has no sizes.</summary>
public sealed class BatchSummaryViewModel : ObservableObject
{
    public BatchSummaryViewModel(BatchSummary summary, ILocalizer l, Action<QuarantineRequest>? openQuarantine = null)
    {
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentNullException.ThrowIfNull(l);
        Title = l[$"Batch.Summary.Title.{summary.End}"];
        var totals = l.Format("Batch.Summary.Totals", summary.Removed, summary.Skipped, summary.WithErrors, l.FormatSize(summary.QuarantinedBytes));
        if (summary.Cancelled + summary.NotProcessed > 0)
        {
            totals += " · " + l.Format("Batch.Summary.NotProcessed", summary.Cancelled + summary.NotProcessed);
        }

        TotalsText = totals;
        RebootRequired = summary.RebootRequired;
        RemovedIds = [.. summary.Items.Where(i => i.Status == BatchItemStatus.Removed).Select(i => i.Program.Id)];
        Rows = [.. summary.Items.Select(i => new BatchSummaryRow(
            i.Program.DisplayName, i.Status, l[$"Batch.Status.{i.Status}"], Details(i, l), i.Summary?.WorkflowId.ToString("N")))];
        FailureText = summary.Code is null ? null : l[$"Batch.Failure.{summary.Code}"];

        // BUG-077-01: the same message as for one program, with the way to the records.
        var removals = summary.Items.Select(i => i.Summary?.Removal).OfType<RemovalSummary>().Where(r => r.KeptOperations.Count > 0).ToList();
        if (removals.Count > 0)
        {
            var operations = removals.SelectMany(r => r.KeptOperations).Distinct().ToList();
            KeptText = l.Format("Summary.Kept.Text", l.Plural("Quarantine.Items", removals.Sum(r => r.KeptInQuarantine)),
                l.FormatSize(removals.Sum(r => r.KeptBytes)));
            ShowKeptCommand = new RelayCommand(() => openQuarantine?.Invoke(new(operations, Erase: false)));
        }
    }

    /// <summary>BUG-077-01: what stayed in quarantine while the quarantine is switched off; null — nothing.</summary>
    public string? KeptText { get; }

    public bool HasKept => KeptText is not null;

    public IRelayCommand? ShowKeptCommand { get; }

    public string Title { get; }

    public string TotalsText { get; }

    public bool RebootRequired { get; }

    public IReadOnlyList<ProgramId> RemovedIds { get; }

    public IReadOnlyList<BatchSummaryRow> Rows { get; }

    public string? FailureText { get; }

    public bool HasFailure => FailureText is not null;

    private static string? Details(BatchItemResult item, ILocalizer l)
    {
        if (item.Summary is null)
        {
            return null;
        }

        var parts = new List<string>();
        if (item.Status == BatchItemStatus.Failed && item.Summary.Native?.Reason is { } why)
        {
            parts.Add(l[$"Uninstall.Reason.{why}"]);
        }

        if (item.LeftoversNotSearched)
        {
            parts.Add(l["Batch.Row.NotSearched"]);
        }

        if (item.StillInstalled)
        {
            parts.Add(l["Batch.Row.StillInstalled"]);
        }
        else if (item.Summary.Removal is { } removal)
        {
            var quarantined = removal.Total.Counts.GetValueOrDefault(RemovalStatus.Quarantined);
            if (quarantined > 0)
            {
                parts.Add(l.Format("Batch.Row.Quarantined", quarantined, l.FormatSize(item.QuarantinedBytes)));
            }

            var permanent = removal.Total.Counts.GetValueOrDefault(RemovalStatus.DeletedPermanently);
            if (permanent > 0)
            {
                var bytes = removal.Items.Where(i => i.Status == RemovalStatus.DeletedPermanently).Sum(i => i.MovedBytes);
                parts.Add(l.Format("Batch.Row.Permanent", permanent, l.FormatSize(bytes)));
            }

            if (removal.KeptInQuarantine > 0)
            {
                parts.Add(l.Format("Batch.Row.Kept", removal.KeptInQuarantine));
            }

            if (removal.ErasedAfterReboot > 0)
            {
                parts.Add(l.Format("Batch.Row.AfterReboot", removal.ErasedAfterReboot));
            }

            var failed = removal.Total.Counts.GetValueOrDefault(RemovalStatus.Failed)
                - removal.Items.Count(i => i.ReasonCode == RemovalItemResult.StoppedPartly);
            if (failed > 0)
            {
                parts.Add(l.Format("Batch.Row.Errors", failed));
            }
        }
        else if (item.Status == BatchItemStatus.Removed)
        {
            parts.Add(l["Batch.Row.NoLeftovers"]);
        }

        if (item.RebootRequired)
        {
            parts.Add(l["Batch.Row.Reboot"]);
        }

        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }
}
