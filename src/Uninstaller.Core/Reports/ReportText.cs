using System.Globalization;
using System.Text;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.Core.Reports;

/// <summary>F-094 FR-3: the plain text of the parts of a report. Names, paths and reasons only, never the content of files.
/// The text is masked later, as a whole.</summary>
public static class ReportText
{
    private const int MaxRows = 5000;

    public static void Program(StringBuilder text, InstalledProgram program)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(program);
        Line(text, $"Program: {program.DisplayName}");
        Line(text, $"Version: {program.Data.Version ?? "-"}");
        Line(text, $"Publisher: {program.Data.Publisher ?? "-"}");
        Line(text, $"Source: {program.SourceId}; traits: {program.Traits}");
        Line(text, $"Entry: {program.Id.Value}");
        foreach (var key in program.LinkedKeys)
        {
            Line(text, $"Linked entry: {key}");
        }

        Line(text, $"Folder: {program.Data.InstallLocation?.ToString() ?? "-"} ({program.PathState})");
        Line(text, $"Uninstall command: {program.Data.UninstallString?.ToString() ?? "-"}");
    }

    public static void Findings(StringBuilder text, WorkflowScan scan, IReadOnlySet<FindingId> marked)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(scan);
        ArgumentNullException.ThrowIfNull(marked);
        Line(text, $"Search: {scan.Result.Status}; findings: {scan.All.Count}");
        if (!scan.Result.FailedProviders.IsDefaultOrEmpty)
        {
            Line(text, $"Failed providers: {string.Join(", ", scan.Result.FailedProviders)}");
        }

        for (var i = 0; i < Math.Min(scan.All.Count, MaxRows); i++)
        {
            var finding = scan.All[i];
            var state = finding.SkipReason is { } skip ? "skipped: " + skip : marked.Contains(new FindingId(i)) ? "[x]" : "[ ]";
            var evidence = string.Join("; ", finding.Evidence);
            Line(text, $"{state} {finding.Target} | {finding.Confidence} | {evidence}");
        }
    }

    public static void Removal(StringBuilder text, RemovalSummary removal)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(removal);
        Line(text, $"Removal: {removal.Items.Count} items; cancelled={removal.Cancelled}; failure={removal.FailureCode ?? "-"}");
        foreach (var item in removal.Items.Take(MaxRows))
        {
            Line(text, $"{item.Status} {item.Finding.Target} | {item.ReasonCode ?? "-"} | {item.Detail ?? "-"}");
        }
    }

    public static void Summary(StringBuilder text, UninstallSummary summary)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(summary);
        Line(text, $"Result: {summary.End}; search={summary.Scan}; code={summary.Code ?? "-"}; reboot={summary.RebootRequired}; forced={summary.Forced}");
        foreach (var record in summary.Steps)
        {
            Line(text, $"Step {record.Step.Id}: {record.State}");
        }

        if (summary.Native is { } native)
        {
            // Never the record itself: its text holds the whole program with the silent uninstall command.
            Line(text, $"Uninstaller: {native.Outcome}; reason={native.Reason?.ToString() ?? "-"}; exit={native.ExitCode}; error={native.SystemError}; entry gone={native.EntryGone}; elapsed={native.Elapsed}");
        }

        if (summary.Refusal is { } refusal)
        {
            Line(text, $"Uninstaller refused (code {refusal.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "-"}); removed by the application={refusal.Removal is not null}; no trusted folder={refusal.NothingRemovable}; files removed={refusal.FilesRemoved}; entry removed={refusal.EntryRemoved}");
            if (refusal.Removal is { } automatic)
            {
                Removal(text, automatic);
            }
        }

        if (summary.Removal is { } removal)
        {
            Removal(text, removal);
        }
    }

    private static void Line(StringBuilder text, FormattableString line) => text.AppendLine(line.ToString(CultureInfo.InvariantCulture));
}
