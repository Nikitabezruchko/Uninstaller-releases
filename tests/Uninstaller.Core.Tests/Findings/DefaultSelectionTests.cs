using Uninstaller.Core.Findings;
using static Uninstaller.Core.Tests.Findings.FindingFixtures;

namespace Uninstaller.Core.Tests.Findings;

/// <summary>F-009 FR-13, FR-14 (S-11). Targets: A — primary, G — additional.</summary>
public sealed class DefaultSelectionTests
{
    /// <summary>S-11: nothing of a lost program (F-093) is ticked; of a package (F-091) only what is certain.</summary>
    [Theory]
    [InlineData(@"lost:C:\Program Files\Zephyr", Confidence.High, false)]
    [InlineData("scoop:python", Confidence.High, true)]
    [InlineData("scoop:python", Confidence.Medium, false)]
    [InlineData("chocolatey:curl", Confidence.Medium, false)]
    [InlineData("reg:HKLM:64:python", Confidence.Medium, true)]
    public async Task LostProgramsAndPackages(string id, Confidence confidence, bool selected)
    {
        using var world = new Uninstaller.Core.Tests.Anchors.AnchorWorld();
        world.Add(id, "Zephyr", @"C:\Program Files\Zephyr");
        var owner = (await world.CaptureAsync(id)).Primary;

        Assert.Equal(new SelectionDefault(true, selected), DefaultSelection.Evaluate(false, owner, FindingGroup.Files, confidence, new ServiceTarget("svc")));
    }

    /// <summary>AC-15 – AC-17, AC-19 directly on the single place, then through Finding.</summary>
    [Theory]
    [InlineData(false, false, FindingGroup.Files, Confidence.High, true, true)]       // AC-15
    [InlineData(false, false, FindingGroup.Files, Confidence.Medium, true, true)]     // AC-15
    [InlineData(false, false, FindingGroup.Files, Confidence.Low, true, false)]       // AC-15
    [InlineData(false, false, FindingGroup.Saves, Confidence.High, true, true)]       // P-100: saves as any other leftover
    [InlineData(false, false, FindingGroup.Saves, Confidence.Low, true, false)]       // P-100
    [InlineData(false, true, FindingGroup.Saves, Confidence.High, true, false)]       // AC-17
    [InlineData(false, true, FindingGroup.Files, Confidence.High, true, false)]       // AC-17
    [InlineData(false, true, FindingGroup.Registry, Confidence.High, true, false)]    // AC-17
    [InlineData(true, true, FindingGroup.Saves, Confidence.High, false, false)]       // AC-19: rule 1 first
    [InlineData(true, false, FindingGroup.Files, Confidence.High, false, false)]      // AC-18
    public void Rules_InOrder(bool skipped, bool additional, FindingGroup group, Confidence confidence, bool selectable, bool selected)
    {
        var targets = Targets();
        var owner = additional ? targets.Additional[0] : targets.Primary;

        Assert.Equal(new SelectionDefault(selectable, selected), DefaultSelection.Evaluate(skipped, owner, group, confidence, new ServiceTarget("svc")));

        var finding = Create(targets, owner, group, confidence, skipped ? OwnedBy(B, "Steam") : null);
        Assert.Equal(selectable, finding.IsSelectable);
        Assert.Equal(selected, finding.IsSelectedByDefault);
    }

    /// <summary>F-050 (S-11): the removal is connected — a service follows the common rules like any other finding; a conflict (S-06) is not selectable.</summary>
    [Fact]
    public void Service_FollowsTheCommonRules_NowThatRemovalIsConnected()
    {
        var targets = Targets();

        Assert.Equal(new SelectionDefault(true, true),
            DefaultSelection.Evaluate(false, targets.Primary, FindingGroup.Services, Confidence.High, new ServiceTarget("svc")));
        Assert.Equal(new SelectionDefault(true, false),
            DefaultSelection.Evaluate(false, targets.Primary, FindingGroup.Services, Confidence.Low, new ServiceTarget("svc")));
        Assert.Equal(new SelectionDefault(false, false),
            DefaultSelection.Evaluate(true, targets.Primary, FindingGroup.Services, Confidence.High, new ServiceTarget("svc")));
    }

    /// <summary>F-051 (replaces the view-only rule of F-033, by the spec): a task follows the general rules of S-11 once its removal is connected.</summary>
    [Theory]
    [InlineData(Confidence.High, true)]
    [InlineData(Confidence.Low, false)]
    public void Task_FollowsTheGeneralRules_ItsRemovalIsConnected(Confidence confidence, bool selected)
    {
        var targets = Targets();

        Assert.Equal(new SelectionDefault(true, selected),
            DefaultSelection.Evaluate(false, targets.Primary, FindingGroup.Tasks, confidence, new ScheduledTaskTarget(@"\Vendor\Task")));
        Assert.Equal(new SelectionDefault(false, false),
            DefaultSelection.Evaluate(true, targets.Primary, FindingGroup.Tasks, confidence, new ScheduledTaskTarget(@"\Vendor\Task")));
    }

    /// <summary>F-052 (S-11): a firewall rule follows the general rules once its removal is connected: High is selected, Low is not, a conflict is not selectable.</summary>
    [Theory]
    [InlineData(Confidence.High, true)]
    [InlineData(Confidence.Low, false)]
    public void FirewallRule_FollowsTheGeneralRules_OnceItsRemovalIsConnected(Confidence confidence, bool selected)
    {
        var targets = Targets();

        Assert.Equal(new SelectionDefault(true, selected),
            DefaultSelection.Evaluate(false, targets.Primary, FindingGroup.Firewall, confidence, new FirewallRuleTarget("rule")));
        Assert.Equal(new SelectionDefault(false, false),
            DefaultSelection.Evaluate(true, targets.Primary, FindingGroup.Firewall, confidence, new FirewallRuleTarget("rule")));
    }

    /// <summary>AC-18: the reason carries the id and the name of the other program.</summary>
    [Fact]
    public void PossiblyOwnedBySteam_IsSkipped_WithProgramData()
    {
        var targets = Targets();

        var finding = Create(targets, targets.Primary, FindingGroup.Files, Confidence.High, OwnedBy(B, "Steam"));

        Assert.Equal(FindingGroup.Skipped, finding.Group);
        Assert.False(finding.IsSelectable);
        Assert.False(finding.IsSelectedByDefault);
        Assert.Equal(SkipReasonKind.PossiblyOwnedByOtherProgram, finding.SkipReason!.Kind);
        var program = Assert.Single(finding.SkipReason.Programs);
        Assert.Equal(B, program.Id);
        Assert.Equal("Steam", program.DisplayName);
        Assert.NotEmpty(program.Evidence);
    }

    /// <summary>AC-20, FR-14: each child decides for itself.</summary>
    [Fact]
    public void Children_EvaluateThemselves()
    {
        var targets = Targets();
        var owner = targets.Primary;
        var plain = Create(targets, owner, FindingGroup.Files, Confidence.High, target: File(@"C:\Users\u\AppData\Roaming\Discord\a.txt"));
        var conflicted = Create(targets, owner, FindingGroup.Files, Confidence.High, OwnedBy(B, "X"), File(@"C:\Users\u\AppData\Roaming\Discord\b.txt"));

        var parent = Finding.Create(Candidate(FindingGroup.Files, Anchor(A)), owner, targets, children: [plain, conflicted]);

        Assert.True(parent.IsSelectable);
        Assert.True(parent.IsSelectedByDefault);
        Assert.True(parent.Children[0].IsSelectedByDefault);
        Assert.False(parent.Children[1].IsSelectable);
        Assert.False(parent.Children[1].IsSelectedByDefault);
    }
}
