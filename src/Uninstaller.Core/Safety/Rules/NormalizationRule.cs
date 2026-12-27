using Uninstaller.Core.Findings;

namespace Uninstaller.Core.Safety.Rules;

/// <summary>S-19 for identifiers (FR-20). Paths are normalized by the guard itself before any rule runs.</summary>
internal sealed class NormalizationRule : ISafetyRule
{
    public SafetyRuleId Id => SafetyRuleId.S19;

    public SafetyVerdict? Check(SafetyCheck check)
    {
        var identifier = check.Target switch
        {
            ServiceTarget service => service.ServiceName,
            ScheduledTaskTarget task => task.TaskPath,
            FirewallRuleTarget rule => rule.RuleId,
            _ => null,
        };

        return identifier is not null && string.IsNullOrWhiteSpace(identifier)
            ? SafetyVerdict.Reject(SafetyRuleId.S19, SafetyReason.EmptyIdentifier)
            : null;
    }
}
