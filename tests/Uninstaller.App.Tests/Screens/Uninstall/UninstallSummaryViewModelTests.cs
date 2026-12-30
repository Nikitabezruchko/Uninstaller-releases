using System.Diagnostics;
using Uninstaller.App.Screens.Uninstall;
using Uninstaller.App.Tests.Screens.Inspector;
using Uninstaller.App.Tests.Screens.Programs;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.App.Tests.Screens.Uninstall;

/// <summary>F-061 FR-9: the summary.</summary>
public sealed class UninstallSummaryViewModelTests
{
    private readonly Findings _f = new();

    private static UninstallSummary Summary(
        NativeOutcome outcome, RemovalSummary? removal = null, WorkflowEnd end = WorkflowEnd.Completed,
        ScanState scan = ScanState.Completed)
    {
        var program = InspectorRig.Program("App");
        return new(Guid.NewGuid(), program, [], new NativeResult(Guid.NewGuid(), program, outcome, TimeSpan.Zero, ExitCode: 0),
            scan, [], removal, outcome == NativeOutcome.RemovedRebootRequired, end, null, null);
    }

    private RemovalSummary Removal(params (RemovalStatus Status, string? Code, int Count)[] parts)
    {
        var items = parts.SelectMany(p => Enumerable.Range(0, p.Count).Select(i =>
            new RemovalItemResult(_f.File($@"C:\x\{p.Status}{i}"), p.Status, p.Code,
                p.Status == RemovalStatus.Quarantined ? 48L * 1024 * 1024 / p.Count : 0))).ToList();
        var counts = items.GroupBy(i => i.Status).ToDictionary(g => g.Key, g => g.Count());
        return new(items, new RemovalTotals(counts, 48 * 1024 * 1024), new Dictionary<RemovalTarget, RemovalTotals>(), false);
    }

    private static UninstallSummaryViewModel View(UninstallSummary summary) =>
        new(summary, 1, ProgramTestData.Localizer(AppLanguage.Ru));

    // P-40 safety-1 S1-1 / T-2 (S-12): what was deleted permanently is never counted as "in quarantine".
    [Fact]
    public void S1_1_MixedQuarantinedAndPermanent_QuarantineBytesExcludePermanent_OwnLine()
    {
        const long Mb = 1L << 20;
        var items = new List<RemovalItemResult>
        {
            new(_f.File(@"C:\x\q"), RemovalStatus.Quarantined, MovedBytes: 3 * Mb, Moved: 1),
            new(_f.File(@"C:\x\p"), RemovalStatus.DeletedPermanently, MovedBytes: 2048 * Mb, Moved: 1),
        };
        var counts = items.GroupBy(i => i.Status).ToDictionary(g => g.Key, g => g.Count());
        var removal = new RemovalSummary(items, new RemovalTotals(counts, 2051 * Mb), new Dictionary<RemovalTarget, RemovalTotals>(), false);

        var vm = View(Summary(NativeOutcome.Removed, removal));

        var l = ProgramTestData.Localizer(AppLanguage.Ru);
        Assert.Contains(vm.Metrics, m => m.Label == "В карантине" && m.Value == "1 · " + l.FormatSize(3 * Mb));
        Assert.Contains(vm.Metrics, m => m.Label == "Удалено навсегда" && m.Value == "1 · " + l.FormatSize(2048 * Mb));
    }

    [Fact]
    public void S1_1_NoPermanentDeletion_NoPermanentLine()
    {
        var vm = View(Summary(NativeOutcome.Removed, Removal((RemovalStatus.Quarantined, null, 2))));

        Assert.DoesNotContain(vm.Metrics, m => m.Label == "Удалено навсегда");
    }

    [Fact]
    public void F046_StoreFailureShowsTheReasonAndTheSystemCode()
    {
        var summary = Summary(NativeOutcome.Error, end: WorkflowEnd.FinishedByUser);
        var program = InspectorRig.Program("App", d => d with { InstallerType = Core.Programs.InstallerType.Store });
        summary = summary with
        {
            Program = program,
            Native = summary.Native! with { ExitCode = null, Reason = NativeReason.SystemError, SystemError = unchecked((int)0x80073CFA) },
        };

        var text = View(summary).NativeText!;

        Assert.Contains("Windows сообщила об ошибке", text, StringComparison.Ordinal);
        Assert.Contains("0x80073CFA", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("JournalUnavailable", "Summary.Failure.JournalUnavailable")]
    public void StopByStepShowsSpecificReason(string code, string key)
    {
        var summary = Summary(NativeOutcome.Removed, end: WorkflowEnd.StoppedByStep) with
        {
            Native = null,
            EndStep = new WorkflowStep("restorePoint", WorkflowStepKind.Plugin),
            Code = code,
        };
        Assert.Equal(ProgramTestData.Localizer(AppLanguage.Ru)[key], View(summary).FailureText);
    }

    [Fact]
    public void AC08_ErrorsAndSkipsAreNamed()
    {
        var vm = View(Summary(NativeOutcome.Removed, Removal(
            (RemovalStatus.Quarantined, null, 12), (RemovalStatus.Skipped, "S-05", 1), (RemovalStatus.Failed, "Busy", 1))));

        Assert.Equal("Удаление завершено с ошибками", vm.Title);
        Assert.Equal(
            ["12 · 48,0 МБ", "1", "1"],
            vm.Metrics.Select(m => m.Value));
        Assert.Equal("Принадлежит другой программе", Assert.Single(vm.Skipped).Reason);
        Assert.Equal("Файл занят другим процессом", Assert.Single(vm.Errors).Reason);
    }

    [Fact]
    public void AC09_10_11_TitlesAndLines()
    {
        var reboot = View(Summary(NativeOutcome.RemovedRebootRequired));
        Assert.True(reboot.RebootRequired);
        Assert.Equal("App удалена", reboot.Title);

        Assert.Equal("Деинсталлятор не найден", View(Summary(NativeOutcome.NotFound, end: WorkflowEnd.Failed)).Title);
        Assert.Equal(
            "Остатки системных компонентов не ищутся",
            View(Summary(NativeOutcome.Removed, scan: ScanState.SkippedSystemComponent)).ScanText);

    }

    [Fact]
    public void NothingMoved_ShowsNoEmptyQuarantineMetric_AndRebootRequirementOnlyInTheBanner()
    {
        var vm = View(Summary(NativeOutcome.RemovedRebootRequired, scan: ScanState.Incomplete));
        var localizer = ProgramTestData.Localizer(AppLanguage.Ru);

        Assert.True(vm.RebootRequired);
        Assert.StartsWith(localizer["Uninstall.Outcome.Removed"], vm.NativeText);
        Assert.DoesNotContain(localizer["Uninstall.Outcome.RemovedRebootRequired"], vm.NativeText);
        Assert.DoesNotContain(vm.Metrics, metric => metric.Label == localizer["Summary.Metric.Quarantined"]);
        Assert.Equal(0, vm.QuarantinedCount);
    }

    [Theory]
    [InlineData(NativeOutcome.Unconfirmed)]
    [InlineData(NativeOutcome.UserCancelled)]
    [InlineData(NativeOutcome.Error)]
    [InlineData(NativeOutcome.PendingReboot)]
    [InlineData(NativeOutcome.WaitStopped)]
    [InlineData(null)]
    public void AC24_UnconfirmedRemoval_NeverClaimsRemovedOrFinished(NativeOutcome? outcome)
    {
        const string title = "Удаление App не подтверждено — программа может быть ещё установлена";
        foreach (var removal in new[]
        {
            Removal((RemovalStatus.Quarantined, null, 2)),
            Removal((RemovalStatus.Quarantined, null, 1), (RemovalStatus.Failed, "Busy", 1)),
            null, // the leftovers were not removed
        })
        {
            var summary = Summary(outcome ?? NativeOutcome.Unconfirmed, removal);
            var vm = View(outcome is null ? summary with { Native = null } : summary);

            Assert.Equal(title, vm.Title);
            if (outcome is null)
            {
                Assert.Null(vm.NativeText);
            }
            else
            {
                Assert.StartsWith(
                    ProgramTestData.Localizer(AppLanguage.Ru)[$"Uninstall.Outcome.{outcome}"], vm.NativeText, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void ProgramRemoved_OnlyForACleanRemoval()
    {
        Assert.True(View(Summary(NativeOutcome.Removed)).ProgramRemoved);
        Assert.False(View(Summary(NativeOutcome.Unconfirmed)).ProgramRemoved);
        Assert.False(View(Summary(NativeOutcome.Removed, Removal((RemovalStatus.Failed, "Busy", 1)))).ProgramRemoved);
    }

    [Collection(PerformanceCollection.Name)]
    public sealed class Speed
    {
        [Fact]
        public void AC18_ThousandItems()
        {
            var tests = new UninstallSummaryViewModelTests();
            var summary = Summary(NativeOutcome.Removed, tests.Removal(
                (RemovalStatus.Failed, "Busy", 500), (RemovalStatus.Skipped, "S-05", 500)));

            var watch = Stopwatch.StartNew();
            var vm = View(summary);

            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), watch.Elapsed.ToString());
            Assert.Equal((500, 500), (vm.Errors.Count, vm.Skipped.Count));
        }
    }
    [Fact]
    public void BUG07701_WhatStayedInTheSwitchedOffQuarantine_IsSaid_WithBothActions()
    {
        var operation = Guid.NewGuid();
        var removal = Removal((RemovalStatus.Quarantined, null, 2)) with
        {
            KeptInQuarantine = 2,
            Erasure = new Dictionary<RemovalTarget, ErasureTotals>
            {
                [_f.File(@"C:\x\owner").Owner] = new(2, 0, 0, KeptBytes: 1L << 30, Operation: operation),
            },
        };
        var asked = new List<Uninstaller.App.Screens.Quarantine.QuarantineRequest>();
        var l = ProgramTestData.Localizer(AppLanguage.Ru);
        var vm = new UninstallSummaryViewModel(Summary(NativeOutcome.Removed, removal), 1, l, asked.Add);

        Assert.True(vm.HasKept);
        Assert.Contains(l.FormatSize(1L << 30), vm.KeptText, StringComparison.Ordinal);
        vm.EraseKeptCommand!.Execute(null);
        vm.ShowKeptCommand!.Execute(null);
        Assert.Equal([true, false], asked.Select(a => a.Erase));
        Assert.All(asked, a => Assert.Equal([operation], a.Operations));
        Assert.False(View(Summary(NativeOutcome.Removed, Removal((RemovalStatus.Quarantined, null, 2)))).HasKept);
    }
}
