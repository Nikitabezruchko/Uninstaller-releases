using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Quarantine;

/// <summary>
/// F-052 FR-4: the outcome of an interrupted firewall rule item. ONLY READS (all rules, the copy in the slot) — never removes or
/// creates anything (architecture test). The manifest is not trusted: the item must be exactly what F-052 writes. No rule of that name
/// + a valid copy = "in quarantine"; a rule of that name still there = "not removed" (a rule is removed in one step, there is no partial
/// change); a failed read (or an unreadable name that could be ours) changes nothing (the item stays incomplete); no valid copy = never
/// offered for restore.
/// </summary>
public sealed class FirewallReconcileRule(IFirewall firewall, ISystemEnvironment environment) : IQuarantineReconcileRule
{
    public bool AppliesTo(QuarantineItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return FirewallRestore.IsOurItem(item, environment);
    }

    public (QuarantineOutcome Outcome, string? ReasonCode)? Reconcile(QuarantineItem item, IFileSystem files)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(files);
        if (!AppliesTo(item))
        {
            return null;
        }

        var copy = FirewallRestore.ReadCopy(item, QuarantineLayout.Join(QuarantineLayout.RecordFolderOf(item.ManifestPath), item.Slot!), files);
        var validCopy = copy is not null && string.Equals(copy.Name, item.Source, StringComparison.Ordinal);

        // The reconciliation is synchronous and runs on a background thread (QuarantineStore): the read cannot deadlock.
        // A SystemIoException ("cannot tell") goes up: TryReconcile leaves the item as it is.
        var rules = Task.Run(() => firewall.GetRulesAsync(CancellationToken.None)).GetAwaiter().GetResult();
        if (!FirewallLocations.AllNamesKnown(rules))
        {
            throw new SystemIoException(IoErrorKind.Other, item.Source, "A rule without a readable name exists: the absence of this rule cannot be proved.");
        }

        return rules.Any(r => FirewallLocations.SameName(r.Name, item.Source))
            ? (QuarantineOutcome.Failed, QuarantineReasons.InterruptedNotMoved)
            : validCopy ? (QuarantineOutcome.Moved, null) : (QuarantineOutcome.Failed, QuarantineReasons.InterruptedNotFound);
    }
}
