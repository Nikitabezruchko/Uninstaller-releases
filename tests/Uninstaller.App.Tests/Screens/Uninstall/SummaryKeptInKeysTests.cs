using Uninstaller.App.Screens.Uninstall;
using Uninstaller.App.Tests.Screens.Inspector;
using Uninstaller.App.Tests.Screens.Programs;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.App.Tests.Screens.Uninstall;

/// <summary>P-93 item 5: what stayed inside a key of the program is named on the final screen.</summary>
public sealed class SummaryKeptInKeysTests
{
    private readonly Findings _f = new();

    private UninstallSummaryViewModel View(Finding holder, RemovalStatus status, string? reason = null)
    {
        var items = new[] { new RemovalItemResult(holder, status, reason) };
        var counts = items.GroupBy(i => i.Status).ToDictionary(g => g.Key, g => g.Count());
        var removal = new RemovalSummary(items, new RemovalTotals(counts, 0), new Dictionary<RemovalTarget, RemovalTotals>(), false);
        var program = InspectorRig.Program("App");
        var summary = new UninstallSummary(Guid.NewGuid(), program, [], new NativeResult(Guid.NewGuid(), program, NativeOutcome.Removed, TimeSpan.Zero, ExitCode: 0),
            ScanState.Completed, [], removal, false, WorkflowEnd.Completed, null, null);
        return new(summary, 1, ProgramTestData.Localizer(AppLanguage.Ru));
    }

    private Finding Holder()
    {
        var holder = _f.Key(@"Software\Leppsoft\Soundpad");
        var key = ((RegistryKeyTarget)holder.Target).Key;
        var session = _f.Key(@"Software\Leppsoft\Soundpad\MainFrame\session").Target;
        var kept = new[]
        {
            new ExcludedElement(session, ExclusionReason.PossiblyOwnedByOtherProgram, null, []),
            new ExcludedElement(new RegistryValueTarget(key, "zoom"), ExclusionReason.PossiblyOwnedByOtherProgram, null, []),
        };
        return holder.WithContents(ContentPlan.Create(ContentMode.ElementWise, kept, [], true));
    }

    [Theory]
    [InlineData(RemovalStatus.Quarantined, null)]
    [InlineData(RemovalStatus.Skipped, "NotEmpty")]
    public void KeptInsideAProgramKey_IsListedAsSkipped(RemovalStatus status, string? reason)
    {
        var vm = View(Holder(), status, reason);

        Assert.Contains(vm.Skipped, l => l.Item.EndsWith(@"MainFrame\session", StringComparison.Ordinal) && l.Reason == "возможно принадлежит другой программе");
        Assert.Contains(vm.Skipped, l => l.Item.EndsWith("zoom", StringComparison.Ordinal));
        Assert.True(vm.HasSkipped);
    }

    [Theory]
    [InlineData(RemovalStatus.NotExecuted, "Cancelled")]
    [InlineData(RemovalStatus.AlreadyAbsent, null)]
    public void KeyThatWasNotProcessed_ListsNothingExtra(RemovalStatus status, string? reason)
    {
        var vm = View(Holder(), status, reason);

        Assert.Empty(vm.Skipped);
    }

    // S-06: only the program's own keys; what stays inside the publisher's key is other programs' business (user, 2026-12-29).
    [Fact]
    public void KeptInsideAPublisherKey_IsNotListed()
    {
        var publisher = Finding.Create(new Candidate(Holder().Target, FindingGroup.Registry,
                [new Evidence(EvidenceKind.ExactPublisherName, Confidence.Low, _f.Main.Program, "x", [], coversContents: true)]), _f.Main, _f.Targets)
            .WithContents(Holder().Contents!);

        var vm = View(publisher, RemovalStatus.Quarantined);

        Assert.Empty(vm.Skipped);
    }
}
