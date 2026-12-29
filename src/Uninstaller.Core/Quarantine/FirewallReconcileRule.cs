using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Quarantine;

/// <summary>
/// F-052 FR-4: the outcome of an interrupted firewall rule item. ONLY READS (all rules, the copy in the slot) — never removes or
/// creates anything (architecture test). The manifest is not trusted: the item must be exactly what F-052 writes. No rule of that name
/// + a valid copy = "in quarantine"; a rule of that name still there = "not removed". A copy of several rules (P-105) is judged rule by
/// rule: all still there = "not removed", the name gone = "in quarantine", anything else = "partly removed" (restorable). A failed read (or an
/// unreadable name that could be ours) changes nothing (the item stays incomplete); no valid copy = never offered for restore.
/// </summary>
public sealed class FirewallReconcileRule(IFirewall firewall, ISystemEnvironment environment) : IQuarantineReconcileRule
{
    public bool AppliesTo(QuarantineItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return SlotCopy.IsOurItem(item, QuarantineItemKind.FirewallRule, environment);
    }

    public (QuarantineOutcome Outcome, string? ReasonCode)? Reconcile(QuarantineItem item, IFileSystem files)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(files);
        if (!AppliesTo(item))
        {
            return null;
        }

        var copy = SlotCopy.Read(item, files, FirewallBackup.DecodeAll) is { } read && FirewallRestore.IsOfItem(read, item) ? read : null;

        // The reconciliation is synchronous and runs on a background thread (QuarantineStore): the read cannot deadlock.
        // A SystemIoException ("cannot tell") goes up: TryReconcile leaves the item as it is.
        var rules = Task.Run(() => firewall.GetRulesAsync(CancellationToken.None)).GetAwaiter().GetResult();
        if (!FirewallLocations.AllNamesKnown(rules))
        {
            throw new SystemIoException(IoErrorKind.Other, item.Source, "A rule without a readable name exists: the absence of this rule cannot be proved.");
        }

        if (!rules.Any(r => FirewallLocations.SameName(r.Name, item.Source)))
        {
            return copy is not null ? (QuarantineOutcome.Moved, null) : (QuarantineOutcome.Failed, QuarantineReasons.InterruptedNotFound);
        }

        if (copy is not { Length: > 1 })
        {
            return (QuarantineOutcome.Failed, QuarantineReasons.InterruptedNotMoved);
        }

        var live = Task.Run(() => firewall.GetRuleDetailsAsync(item.Source, CancellationToken.None)).GetAwaiter().GetResult();
        if (live.Matches != live.Rules.Count
            || live.Rules.Any(r => r.Unreadable.Count > 0 || r.Definition.Source == FirewallRuleSource.Unknown))
        {
            throw new SystemIoException(IoErrorKind.Other, item.Source, "The rules of this name cannot be told in full: what is left is unknown.");
        }

        // By the bytes of EVERY rule of the name: the source is told by name and proves nothing about which rule is there. A rule is
        // still there, so never "in quarantine": nothing missing and no policy = not removed, otherwise partly (the copy is kept).
        var missing = FirewallBackup.Missing(copy, live.Rules.Select(r => r.Data), out _).Count;
        return missing == 0 && live.Rules.All(r => r.Definition.Source == FirewallRuleSource.Local)
            ? (QuarantineOutcome.Failed, QuarantineReasons.InterruptedNotMoved)
            : (QuarantineOutcome.PartiallyDeleted, QuarantineReasons.FirewallPartiallyRemoved);
    }
}
