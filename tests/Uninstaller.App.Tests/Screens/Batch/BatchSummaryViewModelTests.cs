using System.Collections.Immutable;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Batch;
using Uninstaller.App.Tests.Localization;
using Uninstaller.App.Tests.Screens.Uninstall;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Uninstall;
using static Uninstaller.App.Tests.Screens.Programs.ProgramTestData;

namespace Uninstaller.App.Tests.Screens.Batch;

/// <summary>F-076 FR-11: every outcome of a program is named in its row, and only what happened is named.</summary>
[Collection(CultureCollection.Name)]
public sealed class BatchSummaryViewModelTests : IDisposable
{
    private static readonly InstalledProgram Program = P("zephyr", "Zephyr");

    private readonly CultureScope _culture = new();
    private readonly LocalizationService _l = Localizer(AppLanguage.En);
    private readonly Findings _found = new();

    public void Dispose() => _culture.Dispose();

    private static UninstallSummary Summary(RemovalSummary? removal = null, NativeResult? native = null, bool reboot = false) =>
        new(Guid.NewGuid(), Program, [], native, ScanState.NotRun, [], removal, reboot, WorkflowEnd.Completed, null, null);

    private RemovalSummary Removal(int kept = 0, int afterReboot = 0, params (RemovalStatus Status, long Bytes)[] items)
    {
        var results = items.Select((item, i) =>
        {
            var finding = _found.File($@"C:\Zephyr\{i}.dat", size: item.Bytes);
            return new RemovalItemResult(finding, item.Status, item.Status == RemovalStatus.Failed ? "Busy" : null, MovedBytes: item.Bytes);
        }).ToList();
        var counts = results.GroupBy(r => r.Status).ToDictionary(g => g.Key, g => g.Count());
        return new RemovalSummary(results, new RemovalTotals(counts, results.Sum(r => r.MovedBytes)), ImmutableDictionary<RemovalTarget, RemovalTotals>.Empty,
            false, null, kept, afterReboot);
    }

    private string? DetailsOf(BatchItemResult item) => Assert.Single(new BatchSummaryViewModel(new BatchSummary(Guid.NewGuid(), [item], BatchEnd.Completed), _l).Rows).Details;

    [Fact]
    public void EveryOutcomeOfTheLeftovers_IsNamed_WithItsOwnBytes()
    {
        var removal = Removal(kept: 2, afterReboot: 1,
            (RemovalStatus.Quarantined, 1024), (RemovalStatus.Quarantined, 1024), (RemovalStatus.DeletedPermanently, 5 * 1024), (RemovalStatus.Failed, 0));

        var details = DetailsOf(new BatchItemResult(Program, BatchItemStatus.Removed, Summary(removal, reboot: true)));

        Assert.Equal(
            string.Join(" · ", _l.Format("Batch.Row.Quarantined", 2, _l.FormatSize(2048)), _l.Format("Batch.Row.Permanent", 1, _l.FormatSize(5 * 1024)),
                _l.Format("Batch.Row.Kept", 2), _l.Format("Batch.Row.AfterReboot", 1), _l.Format("Batch.Row.Errors", 1), _l["Batch.Row.Reboot"]),
            details);
    }

    [Fact]
    public void WhatDidNotHappen_IsNotNamed()
    {
        Assert.Equal(_l["Batch.Row.NoLeftovers"], DetailsOf(new(Program, BatchItemStatus.Removed, Summary())));
        Assert.Null(DetailsOf(new(Program, BatchItemStatus.Skipped, null)));
        Assert.Null(DetailsOf(new(Program, BatchItemStatus.Skipped, Summary())));
        Assert.Equal(_l["Batch.Row.StillInstalled"], DetailsOf(new(Program, BatchItemStatus.Removed, Summary()) { StillInstalled = true }));
    }

    [Fact]
    public void AFailedProgram_NamesTheReason_AndThatNothingWasSearched()
    {
        var native = new NativeResult(Guid.NewGuid(), Program, NativeOutcome.NotFound, TimeSpan.Zero, Reason: NativeReason.MissingFile);

        var details = DetailsOf(new BatchItemResult(Program, BatchItemStatus.Failed, Summary(native: native)));

        Assert.Equal($"{_l["Uninstall.Reason.MissingFile"]} · {_l["Batch.Row.NotSearched"]}", details);
    }

    [Fact]
    public void Totals_CountTheProgramsThatNeverRan_AndAFailureOfTheBatchIsNamed()
    {
        var summary = new BatchSummary(Guid.NewGuid(),
            [new(Program, BatchItemStatus.Removed, Summary()), new(P("b", "B"), BatchItemStatus.Cancelled, null), new(P("c", "C"), BatchItemStatus.NotProcessed, null)],
            BatchEnd.Failed, "JournalUnavailable");

        var vm = new BatchSummaryViewModel(summary, _l);

        Assert.EndsWith(" · " + _l.Format("Batch.Summary.NotProcessed", 2), vm.TotalsText, StringComparison.Ordinal);
        Assert.True(vm.HasFailure);
        Assert.Equal(_l["Batch.Failure.JournalUnavailable"], vm.FailureText);
        Assert.Equal([Program.Id], vm.RemovedIds);
        Assert.False(new BatchSummaryViewModel(summary with { Code = null }, _l).HasFailure);
    }
}
