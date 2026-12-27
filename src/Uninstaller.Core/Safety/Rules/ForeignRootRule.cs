using System.Collections.Immutable;
using Uninstaller.Core.Findings;

namespace Uninstaller.Core.Safety.Rules;

/// <summary>
/// S-05 (F-027 FR-15..FR-17, ADR-003 p.4, p.10): a file-system target must not lie in the root of a program outside the removal
/// targets, and a folder must not contain the root of ANY other program (foreign or another target). Registered through DI, so it
/// runs in Evaluate AND Recheck; Recheck freshness is the caller's job (a context with an index of the current snapshot, FR-16).
/// No index → every file target is rejected (fail-closed). Other target kinds are not its business.
/// </summary>
public sealed class ForeignRootRule : ISafetyRule
{
    public SafetyRuleId Id => SafetyRuleId.S05;

    public SafetyVerdict? Check(SafetyCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        if (check.Target is not FileSystemTarget target)
        {
            return null;
        }

        if (check.Context.Index is not { } index)
        {
            return SafetyVerdict.Reject(SafetyRuleId.S05, SafetyReason.IndexUnavailable, target.Path.Value);
        }

        var owners = index.GetOwners(target.Path);
        if (owners.Programs.Count > 0 && !owners.HasTarget)
        {
            return SafetyVerdict.Reject(SafetyRuleId.S05, SafetyReason.InsideForeignRoot, owners.Root!.Value)
                with { Programs = [.. owners.Programs.Select(p => p.Id)] };
        }

        // F-082 FR-8: EvaluateContainer lifts only this step (roots of other programs inside the folder).
        if (!target.IsDirectory || check.AllowsContainedRoots)
        {
            return null;
        }

        var below = index.GetProgramsWithRootsBelow(target.Path);
        if (below.Count == 0)
        {
            return null;
        }

        // A = the targets that own the folder. An ownerless folder whose roots below all belong to ONE target is that target's.
        // Two targets below an ownerless folder — rejected: removing it would take the unticked additional target with it.
        var owning = owners.Programs.Where(p => p.Target is not null).Select(p => p.Target!).ToList();
        if (owning.Count == 0 && below[0].Target is { } single && below.All(p => ReferenceEquals(p.Target, single)))
        {
            owning.Add(single);
        }

        var others = below.Where(p => p.Target is null || !owning.Contains(p.Target)).Select(p => p.Id).ToImmutableArray();
        return others.IsEmpty
            ? null
            : SafetyVerdict.Reject(SafetyRuleId.S05, SafetyReason.ContainsOtherProgramRoot, target.Path.Value) with { Programs = others };
    }
}
