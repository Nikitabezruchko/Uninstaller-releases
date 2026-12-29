using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Quarantine;

/// <summary>
/// F-052 FR-5 (after <c>TaskRestore</c>): before the FIRST write the store, the copy and its match with the intent (kind, slot, name,
/// size), the safety of the destination (the guard's Recheck in the restore context, S-03, S-05/S-06 on the fresh index, S-13) and of the
/// program of EVERY saved rule are checked; a name that any rule carries (any store, enabled or not, unreadable) → conflict, nothing is
/// created. One exception (P-105): the copy holds several rules of the name and what carries it now is a part of them (local, byte
/// equal) — after a partial removal or restore only the missing ones are created (none: the set is already back).
/// Only CREATING rules, one call each (never replacing, merging or widening), never touching the general settings; after each the result
/// is read and compared. A partial failure is reported and NOT undone by deleting (S-12). THE ONLY caller of IFirewall.AddAsync
/// (architecture test).
/// </summary>
internal static class FirewallRestore
{
    public static async Task<RestoreOutcome> ExecuteAsync(RestoreAction action, IFirewall firewall)
    {
        var item = action.Item;
        var store = action.Store ?? throw new ArgumentException("A restore action is created by RestoreExecutor only.", nameof(action));
        if (SlotCopy.Open(item, QuarantineItemKind.FirewallRule, store, FirewallBackup.DecodeAll, c => IsOfItem(c, item), out var copy) is { } unusable)
        {
            return unusable;
        }

        // A copy that could not be recreated as it was (a package, authorized users, an unplain name) is never created.
        if (copy.Any(r => FirewallBackup.RestoreRefusal(r, []) is not null))
        {
            return new(RestoreStatus.Rejected, "CannotRestoreFully", Rule: SafetyRuleId.S12);
        }

        var name = copy[0].Name;
        var verdict = store.Guard.Recheck(new FirewallRuleTarget(name), action.Context);
        if (!verdict.IsAllowed)
        {
            return new(RestoreStatus.Rejected, verdict.Reason.ToString(), Rule: verdict.Rule ?? SafetyRuleId.S19);
        }

        foreach (var rule in copy)
        {
            if (PathRejection(rule, action, store) is { } unsafePath)
            {
                return unsafePath;
            }
        }

        var added = 0;
        try
        {
            // A name is free only if NO rule carries it (also policy, disabled, unreadable ones) and every name can be read.
            var rules = await firewall.GetRulesAsync(CancellationToken.None).ConfigureAwait(false);
            if (!FirewallLocations.AllNamesKnown(rules))
            {
                return new(RestoreStatus.Failed, "CheckFailed");
            }

            var same = rules.Where(r => FirewallLocations.SameName(r.Name, name)).ToList();
            var present = new List<FirewallRuleData>();
            IReadOnlyList<FirewallRuleData> missing = copy;
            if (same.Count > 0)
            {
                if (copy.Length == 1 || same.Count > copy.Length || same.Any(r => r.Definition is not { Source: FirewallRuleSource.Local }))
                {
                    return new(RestoreStatus.Conflict, "NameTaken");
                }

                var live = await firewall.GetRuleDetailsAsync(name, CancellationToken.None).ConfigureAwait(false);
                if (live.Matches != same.Count || live.Rules.Count != same.Count
                    || live.Rules.Any(r => r.Definition.Source != FirewallRuleSource.Local || r.Unreadable.Count > 0))
                {
                    return new(RestoreStatus.Conflict, "NameTaken");
                }

                present = [.. live.Rules.Select(r => r.Data)];
                missing = FirewallBackup.Missing(copy, present, out var foreign);
                if (foreign)
                {
                    return new(RestoreStatus.Conflict, "NameTaken");
                }
            }

            // Block rules first: a restore that stops in the middle must not leave only the allowing ones.
            FirewallRuleDetailsRead? actual = null;
            foreach (var rule in missing.OrderBy(r => r.Allow))
            {
                var addResult = await firewall.AddAsync(rule, present.Count, CancellationToken.None).ConfigureAwait(false);
                if (addResult == FirewallAddResult.AlreadyExists)
                {
                    return added == 0 ? new(RestoreStatus.Conflict, "NameTaken") : NotConfirmed();
                }

                added++;
                present.Add(rule);

                actual = await firewall.GetRuleDetailsAsync(name, CancellationToken.None).ConfigureAwait(false);
                if (actual.Matches == 0)
                {
                    return NotConfirmed(); // Add said "created": never reported as a plain failure
                }

                // Another number of rules (Windows replaced a rule of the name, or made two): stop. A rule that only came back
                // different does not stop the others; it is reported at the end.
                if (actual.Matches != present.Count || actual.Rules.Count != present.Count)
                {
                    break;
                }
            }

            var differences = actual is null ? [] : Differences(present, actual);
            if (differences.Count > 0)
            {
                store.Logger.LogError("Partial firewall rule restore of {Name}: differs: {Remaining}", name, string.Join(", ", differences));
                return new(RestoreStatus.Partial, "SettingsDiffer", Details: differences, SetIsBack: present.Count == copy.Length && AllBack(copy, actual!));
            }

            return new(RestoreStatus.Restored, ActualPath: item.Source);
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.AlreadyExists && added == 0)
        {
            return new(RestoreStatus.Conflict, "NameTaken");
        }
        catch (SystemIoException e)
        {
            // After a created rule a failed read-back is a partial result (the rule exists), never a plain failure; no rollback by deleting.
            return added > 0 ? NotConfirmed() : new(RestoreStatus.Failed, e.Kind.ToString());
        }
    }

    private static RestoreOutcome NotConfirmed() => new(RestoreStatus.Partial, "CreateNotConfirmed", Details: ["CreateNotConfirmed"]);

    /// <summary>What differs between the rules that must carry the name now and those that do; empty when they are the same.</summary>
    private static List<string> Differences(List<FirewallRuleData> expected, FirewallRuleDetailsRead actual)
    {
        if (actual.Matches != expected.Count || actual.Rules.Count != expected.Count)
        {
            return [actual.Matches < expected.Count ? "Missing" : "Duplicate"];
        }

        var missing = FirewallBackup.Missing(expected, actual.Rules.Select(r => r.Data), out _);
        List<string> differences = [.. actual.Rules.SelectMany(r => r.Unreadable).Select(u => "Unreadable:" + u)];
        if (missing.Count > 0)
        {
            var keys = expected.Select(FirewallBackup.Key).ToHashSet(StringComparer.Ordinal);
            var other = actual.Rules.Select(r => r.Data).FirstOrDefault(d => !keys.Contains(FirewallBackup.Key(d)));
            differences.InsertRange(0, other is null ? ["Missing"] : FirewallBackup.Differences(missing[0], other));
        }

        return differences;
    }

    /// <summary>Asked only after every rule of the copy was there or created. Each has its own rule again: the number is the same, all are readable and each copied rule that
    /// is not found as it was has a changed one in its place (a twin of another rule in its place is a loss).</summary>
    private static bool AllBack(IReadOnlyList<FirewallRuleData> copy, FirewallRuleDetailsRead actual)
    {
        if (actual.Matches != copy.Count || actual.Rules.Count != copy.Count
            || actual.Rules.Any(r => r.Unreadable.Count > 0 || r.Definition.Source != FirewallRuleSource.Local))
        {
            return false;
        }

        var keys = copy.Select(FirewallBackup.Key).ToHashSet(StringComparer.Ordinal);
        return FirewallBackup.Missing(copy, actual.Rules.Select(r => r.Data), out _).Count
            == actual.Rules.Count(r => !keys.Contains(FirewallBackup.Key(r.Data)));
    }

    /// <summary>The copy is the rules of the record; the case counts (rules that differ only in it may exist side by side).</summary>
    internal static bool IsOfItem(IReadOnlyList<FirewallRuleData> copy, QuarantineItem item) =>
        copy.All(r => string.Equals(r.Name, item.Source, StringComparison.Ordinal));

    /// <summary>S-03, S-13, S-05/S-06 for the program of the rule in the context of the restore; no list of programs — no write.</summary>
    private static RestoreOutcome? PathRejection(FirewallRuleData copy, RestoreAction action, QuarantineStore store)
    {
        if (action.Context.Index is not { } index)
        {
            return new(RestoreStatus.Rejected, "ProgramListUnavailable", Rule: SafetyRuleId.S05);
        }

        try
        {
            var normalizer = new PathNormalizer(store.Environment, store.Files);
            if (store.Environment.GetKnownFolder(KnownFolder.Windows) is not { } folder
                || normalizer.Normalize(folder, PathInputKind.Literal) is not { IsSuccess: true } windows)
            {
                return new(RestoreStatus.Rejected, "CheckFailed", Rule: SafetyRuleId.S03);
            }

            if (FirewallLocations.ExeOf(copy.ApplicationName, normalizer) is not { } exe)
            {
                return new(RestoreStatus.Rejected, "InvalidCommand", Rule: SafetyRuleId.S19);
            }

            if (exe.IsSameOrDescendantOf(windows.Value))
            {
                return new(RestoreStatus.Rejected, "WindowsPath", Rule: SafetyRuleId.S03);
            }

            // As at the removal (S-13): no link in the path, nothing that is not a plain file there. A MISSING program is fine: the typical
            // leftover is a rule whose program the native uninstaller deleted, and a rule starts nothing.
            if (!ScanChecks.LinkFree(store.Files, exe, store.Logger, "firewall") || !ScanChecks.TargetUsable(store.Files, exe, store.Logger, "firewall"))
            {
                return new(RestoreStatus.Rejected, "ExecutableMissing", Rule: SafetyRuleId.S13);
            }

            if (index.GetOwners(exe).Programs.Any(o => o.Target is null))
            {
                return new(RestoreStatus.Rejected, "ForeignPath", Rule: SafetyRuleId.S05);
            }

            // S-06, as at the removal: a program of the list (not of this record) that claims the exe blocks.
            return new OwnershipResolver(index, []).FindConflicts(new FirewallRuleTarget(copy.Name), Confidence.High, [exe]).IsEmpty
                ? null
                : new(RestoreStatus.Rejected, "ForeignPath", Rule: SafetyRuleId.S05);
        }
        catch (SystemIoException)
        {
            return new(RestoreStatus.Rejected, "CheckFailed", Rule: SafetyRuleId.S13);
        }
    }
}
