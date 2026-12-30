using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Uninstaller.App.Screens.Quarantine;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Inspector;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.App.Screens.Uninstall;

/// <summary>A line of the "Errors" / "Skipped" lists.</summary>
public sealed record SummaryLine(string Item, string Reason);

/// <summary>F-061 FR-9: the honest outcome of the workflow. Built once, no I/O.</summary>
public sealed class UninstallSummaryViewModel : ObservableObject
{
    public UninstallSummaryViewModel(UninstallSummary summary, int foundCount, ILocalizer l, Action<QuarantineRequest>? openQuarantine = null)
    {
        ArgumentNullException.ThrowIfNull(summary);
        ArgumentNullException.ThrowIfNull(l);
        var refusal = summary.Refusal;
        // F-057: after a refused uninstaller there may be two executions; the screen adds them up.
        RemovalSummary[] runs = [.. new[] { refusal?.Removal, summary.Removal }.OfType<RemovalSummary>()];
        RemovalItemResult[] items = [.. runs.SelectMany(r => r.Items)];
        var errors = Lines(items, RemovalStatus.Failed, l);
        var skipped = Lines(items, RemovalStatus.Skipped, l);
        skipped.AddRange(KeptInKeys(items, l));
        Errors = errors;
        Skipped = skipped;

        // BUG-049-01: a finding cut short by "Stop" is listed with the errors, but it does not make the run one "with errors".
        var titleKey = TitleKey(summary, items.Any(i => i.IsError));
        Title = l.Format(titleKey, summary.Program.DisplayName);
        ProgramRemoved = titleKey is "Summary.Title.Removed" or "Summary.Title.Forced";
        if (summary.Native is { } native)
        {
            // The reboot banner already presents this requirement. Preserve the native wording if the banner is absent.
            var displayedOutcome = summary.RebootRequired && native.Outcome == NativeOutcome.RemovedRebootRequired
                ? NativeOutcome.Removed
                : native.Outcome;
            var outcome = l[$"Uninstall.Outcome.{displayedOutcome}"];
            NativeText = native.ExitCode is { } code ? $"{outcome} {l.Format("Question.Code", code)}" : outcome;
            if (summary.Program.Data.InstallerType == InstallerType.Store)
            {
                // F-046: there is no uninstaller window, so the reason and the system code are shown here.
                if (native.Reason is { } why) NativeText = $"{NativeText} — {l[$"Uninstall.Reason.{why}"]}";
                if (native.SystemError is { } error) NativeText = $"{NativeText} {l.Format("Question.Code", $"0x{error:X8}")}";
            }
        }

        if (summary.Forced && summary.Native is null)
        {
            NativeText = l["Summary.Native.Skipped"]; // F-057 FR-4: never an uninstaller outcome the run did not have
        }

        ScanText = summary.Scan switch
        {
            ScanState.Completed => l[foundCount == 0 ? "Summary.Scan.Nothing" : "Summary.Scan.Completed"],
            ScanState.Incomplete => summary.UncheckedGroups.IsDefaultOrEmpty
                ? l["Results.Incomplete"]
                : l.Format("Results.IncompleteGroups", string.Join(", ", summary.UncheckedGroups.Select(g => l[$"Enum.FindingGroup.{g}"]))),
            ScanState.SkippedSystemComponent => l["Summary.Scan.System"],
            ScanState.Cancelled => l["Summary.Scan.Cancelled"],
            ScanState.Failed => l["Summary.Scan.Failed"],
            _ => null,
        };

        int Count(RemovalStatus status) => runs.Sum(r => r.Total.Counts.GetValueOrDefault(status));
        var quarantined = Count(RemovalStatus.Quarantined);
        QuarantinedCount = quarantined;
        // S-12: bytes of "In quarantine" are only those of Quarantined items; what was deleted permanently is its own line.
        var quarantinedBytes = Bytes(items, RemovalStatus.Quarantined);
        var metrics = new List<InspectorMetric>();
        if (quarantined > 0)
        {
            metrics.Add((l["Summary.Metric.Quarantined"], $"{quarantined} · {l.FormatSize(quarantinedBytes)}"));
        }
        var permanent = Count(RemovalStatus.DeletedPermanently);
        if (permanent > 0)
        {
            metrics.Add((l["Summary.Metric.Permanent"], $"{permanent} · {l.FormatSize(Bytes(items, RemovalStatus.DeletedPermanently))}"));
        }

        var keptCount = runs.Sum(r => r.KeptInQuarantine);
        Add(metrics, l["Summary.Metric.Kept"], keptCount);

        // BUG-077-01: the quarantine is off, yet something stayed in it (a stop, a failure): said outright, with the way out.
        Guid[] operations = [.. runs.SelectMany(r => r.KeptOperations).Distinct()];
        if (keptCount > 0 && operations.Length > 0)
        {
            KeptText = l.Format("Summary.Kept.Text", l.Plural("Quarantine.Items", keptCount), l.FormatSize(runs.Sum(r => r.KeptBytes)));
            EraseKeptCommand = new RelayCommand(() => openQuarantine?.Invoke(new(operations, Erase: true)));
            ShowKeptCommand = new RelayCommand(() => openQuarantine?.Invoke(new(operations, Erase: false)));
        }
        Add(metrics, l["Summary.Metric.AfterReboot"], runs.Sum(r => r.ErasedAfterReboot));
        Add(metrics, l["Summary.Metric.Skipped"], skipped.Count);
        Add(metrics, l["Summary.Metric.Errors"], errors.Count);
        Add(metrics, l["Summary.Metric.NotExecuted"], Count(RemovalStatus.NotExecuted));
        if (summary.Library is { } library)
        {
            // F-069 FR-10, FR-7: the games are counted apart from the leftovers; a game that is still installed is named.
            Add(metrics, l["Summary.Metric.GamesRemoved"], library.Removed);
            Add(metrics, l["Summary.Metric.GamesKept"], library.Kept);
            Add(metrics, l["Summary.Metric.GamesNotRemoved"], library.NotRemoved.Length);
            metrics.AddRange(library.NotRemoved.Select(g => (InspectorMetric)(l["Summary.Metric.GameNotRemoved"], g.Name)));
            Add(metrics, l["Summary.Metric.GameFindings"], library.GameFindings);
        }

        Metrics = metrics;

        RebootRequired = summary.RebootRequired;
        if (refusal is not null)
        {
            var lines = new List<string>
            {
                refusal.ExitCode is { } exit ? l.Format("Summary.Refusal", exit) : l["Summary.Refusal.NotStarted"],
            };
            if (refusal.NothingRemovable)
            {
                lines.Add(l[refusal.SearchIncomplete ? "Summary.Refusal.Incomplete" : "Summary.Refusal.Nothing"]);
                if (refusal.HeldBy is { } holder)
                {
                    lines.Add(l.Format("Summary.Refusal.HeldBy", holder));
                }
            }

            RefusalText = string.Join(Environment.NewLine, lines);
        }

        // Nothing was found: the line about the search already says so.
        NoRemovalText = runs.Length > 0 || (foundCount == 0 && summary.Scan == ScanState.Completed) ? null : l["Summary.NotRemoved"];

        // Nothing ran yet and the reason is the uninstaller itself (not the journal or a changed entry): "Uninstall" again goes without it.
        CanRetryWithoutUninstaller = refusal is null && summary.Native is { Outcome: NativeOutcome.StartFailed, Reason: NativeReason.SystemError or NativeReason.UnelevatedRequired }
            && summary.Program.Data.InstallerType is not (InstallerType.Store or InstallerType.Scoop or InstallerType.Chocolatey)
            && ForcedUninstallGuard.IsOffered(summary.Program);
        if (summary.End == WorkflowEnd.Failed || (summary.End == WorkflowEnd.StoppedByStep))
        {
            var key = CanRetryWithoutUninstaller ? "Summary.Failure.StartFailedRetry" : $"Summary.Failure.{summary.Code}";
            var text = l[key];
            FailureText = text == "[" + key + "]" ? l["Summary.Failure.Unexpected"] : text;
        }
    }

    public string Title { get; }

    /// <summary>The run ended as its title says: the program is gone (or, forced, its traces are). The only case of the toast and the check mark.</summary>
    public bool ProgramRemoved { get; }

    public string? NativeText { get; }

    /// <summary>F-057: the uninstaller refused; null - it did not.</summary>
    public string? RefusalText { get; }

    public string? ScanText { get; }

    public int QuarantinedCount { get; }

    public IReadOnlyList<InspectorMetric> Metrics { get; }

    public IReadOnlyList<SummaryLine> Errors { get; }

    public IReadOnlyList<SummaryLine> Skipped { get; }

    public bool HasErrors => Errors.Count > 0;

    public bool HasSkipped => Skipped.Count > 0;

    public bool RebootRequired { get; }

    /// <summary>BUG-077-01: what stayed in quarantine while the quarantine is switched off; null — nothing.</summary>
    public string? KeptText { get; }

    public bool HasKept => KeptText is not null;

    public IRelayCommand? EraseKeptCommand { get; }

    public IRelayCommand? ShowKeptCommand { get; }

    public string? NoRemovalText { get; }

    public string? FailureText { get; }

    /// <summary>F-057: the next removal of this program may go without its uninstaller.</summary>
    public bool CanRetryWithoutUninstaller { get; }

    private static long Bytes(RemovalItemResult[] items, RemovalStatus status) =>
        items.Where(i => i.Status == status).Sum(i => i.MovedBytes);

    private static void Add(List<InspectorMetric> metrics, string label, int count)
    {
        if (count > 0)
        {
            metrics.Add((label, count.ToString(System.Globalization.CultureInfo.CurrentCulture)));
        }
    }

    private static List<SummaryLine> Lines(RemovalItemResult[] items, RemovalStatus status, ILocalizer l) =>
        [.. items.Where(i => i.Status == status)
            .Select(i => new SummaryLine(FindingText.Name(i.Finding.Target, l), FindingText.RemovalReason(i.ReasonCode, l)))];

    /// <summary>A key of the removed program itself: found by more than the publisher's name, and not a shared one.</summary>
    private static bool IsOwnKey(Finding finding) => finding.Target is RegistryKeyTarget
        && finding.Evidence.Any(e => e.Kind is not (EvidenceKind.ExactPublisherName or EvidenceKind.CommonPublisherName))
        && !finding.Evidence.Any(e => e.Data.ContainsKey(EvidenceDataKeys.SharedFolder));

    /// <summary>P-93: what the search itself left inside a key of the program (S-06, a protected or unreadable element) is not an item
    /// of the removal, yet the user must see it (S-06: user's decision of 2026-12-29 - the program's own keys only, whatever the
    /// setting about other programs says). Only for keys the run actually reached; an element with its own item is listed there.</summary>
    private static IEnumerable<SummaryLine> KeptInKeys(RemovalItemResult[] items, ILocalizer l)
    {
        var own = items.Select(i => i.Finding.Target).ToHashSet();
        return items
            .Where(i => IsOwnKey(i.Finding) && i.Status is not (RemovalStatus.NotExecuted or RemovalStatus.AlreadyAbsent)
                && (i.Status != RemovalStatus.Skipped || i.ReasonCode == "NotEmpty"))
            .SelectMany(i => i.Finding.Contents?.Excluded ?? [])
            .Where(e => !own.Contains(e.Target))
            .DistinctBy(e => e.Target)
            .Select(e => new SummaryLine(FindingText.Name(e.Target, l), l[$"Results.Exclusion.{e.Reason}"]));
    }

    private static string TitleKey(UninstallSummary summary, bool hasErrors)
    {
        if (summary.End == WorkflowEnd.UninstallerNotFound || summary.Native?.Outcome == NativeOutcome.NotFound)
        {
            return "Summary.Title.NotFound";
        }

        if (summary.Forced && summary.End == WorkflowEnd.Completed && !hasErrors)
        {
            return "Summary.Title.Forced"; // the search of the traces is done; the program itself was not uninstalled by us
        }

        // F-057 (P-109): after a refusal "removed" needs both the files and the entry to be gone.
        if (summary.Refusal is { } refusal && summary.End == WorkflowEnd.Completed)
        {
            return !refusal.FilesRemoved ? "Summary.Title.Unconfirmed"
                : !refusal.EntryRemoved ? "Summary.Title.FilesRemoved"
                : hasErrors ? "Summary.Title.Errors" : "Summary.Title.Removed";
        }

        // Reached the end without a confirmed removal (the user chose to search anyway, F-061 FR-9 p.1): above the errors, and the
        // title claims neither "removed" nor "finished".
        var confirmed = summary.Native?.Outcome
            is NativeOutcome.Removed or NativeOutcome.AlreadyRemoved or NativeOutcome.RemovedRebootRequired;
        if (summary.End == WorkflowEnd.Completed && !confirmed)
        {
            return "Summary.Title.Unconfirmed";
        }

        if (hasErrors || summary.End == WorkflowEnd.Failed)
        {
            return "Summary.Title.Errors";
        }

        return summary.End == WorkflowEnd.Completed ? "Summary.Title.Removed" : "Summary.Title.Interrupted";
    }
}
