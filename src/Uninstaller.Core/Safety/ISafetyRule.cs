using Uninstaller.Core.Findings;

namespace Uninstaller.Core.Safety;

/// <summary>
/// One rule check. Rules must decide the same way in both operations (FR-2); <see cref="IsRecheck"/> only says whether cached
/// data may be used (false: Evaluate may use <see cref="SafetyContext"/>-scoped caches; true: read everything fresh).
/// </summary>
public sealed class SafetyCheck
{
    internal SafetyCheck(FindingTarget target, SafetyContext context, bool isRecheck, bool allowsContainedRoots = false)
    {
        Target = target;
        Context = context;
        IsRecheck = isRecheck;
        AllowsContainedRoots = allowsContainedRoots;
    }

    /// <summary>F-082 FR-8 (<see cref="ISafetyGuard.EvaluateContainer"/>): S-05 skips only its "roots of other programs inside the folder"
    /// step; every other rule and S-05 "inside a foreign root" are unchanged.</summary>
    public bool AllowsContainedRoots { get; }

    /// <summary>Already re-normalized by the guard.</summary>
    public FindingTarget Target { get; }

    public SafetyContext Context { get; }

    public bool IsRecheck { get; }
}

/// <summary>
/// A guard rule (F-008 FR-2, ADR-010 p.4). Additional rules (S-05 — F-027, S-09 — F-029) come from DI and run after the built-in
/// ones in Evaluate AND Recheck. An exception thrown by a rule is a rejection CheckFailed attributed to <see cref="Id"/>.
/// </summary>
public interface ISafetyRule
{
    /// <summary>Attribution of CheckFailed when the rule throws.</summary>
    SafetyRuleId Id { get; }

    /// <returns>null — no objection; a rejection; or (built-in only) an Allow carrying TargetLink.</returns>
    SafetyVerdict? Check(SafetyCheck check);
}
