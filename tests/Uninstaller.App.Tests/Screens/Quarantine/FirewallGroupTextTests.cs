using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Quarantine;
using Uninstaller.App.Screens.Uninstall;
using Uninstaller.App.Tests.Screens.Programs;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Settings;

namespace Uninstaller.App.Tests.Screens.Quarantine;

/// <summary>P-105: the user sees that a name stands for several rules, and can restore a partly removed set.</summary>
public sealed class FirewallGroupTextTests
{
    [Theory]
    [InlineData(AppLanguage.Ru, "правил: 4")]
    [InlineData(AppLanguage.En, "rules: 4")]
    public void TheNumberOfRulesIsShown_AndAPartlyRemovedSetCanBeRestored(AppLanguage language, string expected)
    {
        var l = ProgramTestData.Localizer(language);
        var evidence = new Evidence(EvidenceKind.FirewallApplication, Confidence.High, new("z"), "firewall:frost",
            [new(EvidenceDataKeys.Exe, @"C:\Z\z.exe"), new(EvidenceDataKeys.FirewallRuleCount, "4")]);
        var item = new QuarantineItem(Guid.NewGuid(), 1, @"C:\q\manifest.jsonl", @"C:\q", QuarantineItemKind.FirewallRule, "FirewallRule",
            "frost.exe", null, null, 0, 10, @"firewall\1.json", new Dictionary<string, string> { ["rules"] = "4" },
            QuarantineItemState.PartiallyDeleted, QuarantineReasons.FirewallPartiallyRemoved);
        var row = new QuarantineItemRow(item, false, l);

        Assert.Contains(expected, FindingText.Evidence(evidence, l), StringComparison.Ordinal);
        Assert.Equal($"frost.exe  ({expected})", row.SourceText);
        Assert.True(row.CanRestore);
        Assert.False(row.CanPurge);
        Assert.DoesNotContain("[", row.ReasonText, StringComparison.Ordinal);
    }
}
