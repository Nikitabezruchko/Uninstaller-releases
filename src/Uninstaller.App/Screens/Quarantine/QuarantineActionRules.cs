using Uninstaller.Core.Quarantine;

namespace Uninstaller.App.Screens.Quarantine;

/// <summary>Why every action of a record is switched off (F-043 FR-5). The order is the priority of the shown explanation.</summary>
public enum RecordBlock
{
    None,
    Untrusted,
    Damaged,
    IncompatibleVersion,
    InUse,
}

/// <summary>F-043 FR-5, FR-6, FR-9: what may be acted on. Pure functions of manifest data; no I/O.</summary>
public static class QuarantineActionRules
{
    private const string HiveKey = "hive";
    private const string SidKey = "sid";

    public static RecordBlock BlockOf(QuarantineRecord record, bool isLive)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Flags.HasFlag(QuarantineRecordFlags.Untrusted))
        {
            return RecordBlock.Untrusted;
        }

        if ((record.Flags & (QuarantineRecordFlags.Damaged | QuarantineRecordFlags.NoHeader)) != 0)
        {
            return RecordBlock.Damaged;
        }

        if (record.Flags.HasFlag(QuarantineRecordFlags.IncompatibleVersion))
        {
            return RecordBlock.IncompatibleVersion;
        }

        return isLive ? RecordBlock.InUse : RecordBlock.None;
    }

    /// <summary>F-040: "in quarantine", and "partially deleted" for the registry and for firewall rules that share a name (P-105).</summary>
    public static bool CanRestore(QuarantineItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item.State == QuarantineItemState.InQuarantine
            || (item.State == QuarantineItemState.PartiallyDeleted && item.Kind is QuarantineItemKind.RegistryKey or QuarantineItemKind.RegistryValue or QuarantineItemKind.FirewallRule);
    }

    /// <summary>F-041 FR-3: only "in quarantine"; pending, unfinished, failed, partially deleted are never purged.</summary>
    public static bool CanPurge(QuarantineItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item.State == QuarantineItemState.InQuarantine;
    }

    public static bool IsFileKind(QuarantineItemKind kind) => kind is QuarantineItemKind.File or QuarantineItemKind.Directory or QuarantineItemKind.Link;

    /// <summary>
    /// P-94: the items of one block. Upper: everything that is not restored, erased or taken off the list; lower: the restored ones.
    /// A record with problem flags is not split: it stays whole in the upper block, with its actions off.
    /// </summary>
    public static IReadOnlyList<QuarantineItem> ItemsOf(QuarantineRecord record, bool restored)
    {
        ArgumentNullException.ThrowIfNull(record);
        var items = record.Parts.SelectMany(p => p.Items).OrderBy(i => i.Number);
        if (record.Flags != QuarantineRecordFlags.None)
        {
            return restored ? [] : [.. items];
        }

        return restored
            ? [.. items.Where(i => i.State == QuarantineItemState.Restored)]
            : [.. items.Where(i => i.State is not (QuarantineItemState.Restored or QuarantineItemState.Purged
                or QuarantineItemState.DeletedPermanently or QuarantineItemState.Dismissed))];
    }

    /// <summary>The record has no item left to act on: every one is restored, purged, deleted permanently or taken off the list.</summary>
    public static bool IsFinished(QuarantineRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var items = record.Parts.SelectMany(p => p.Items).ToList();
        return items.All(i => i.State is QuarantineItemState.Restored or QuarantineItemState.Purged or QuarantineItemState.DeletedPermanently
            or QuarantineItemState.Dismissed);
    }

    /// <summary>FR-6: <paramref name="ancestor"/> is a registry key of the same record that contains the key <paramref name="descendant"/>
    /// (same hive and user, the view is not compared: Source is the physical key; case-insensitive; a backslash boundary: "A" is not an ancestor of "AB").</summary>
    public static bool IsAncestorKey(QuarantineItem ancestor, QuarantineItem descendant)
    {
        ArgumentNullException.ThrowIfNull(ancestor);
        ArgumentNullException.ThrowIfNull(descendant);
        return ancestor.Kind == QuarantineItemKind.RegistryKey && descendant.Kind == QuarantineItemKind.RegistryKey
            && ancestor.OperationId == descendant.OperationId && !SameItem(ancestor, descendant)
            && descendant.Source.Length > ancestor.Source.Length
            && descendant.Source[ancestor.Source.Length] == '\\'
            && descendant.Source.StartsWith(ancestor.Source, StringComparison.OrdinalIgnoreCase)
            && SameData(ancestor, descendant, HiveKey) && SameData(ancestor, descendant, SidKey);
    }

    public static bool SameItem(QuarantineItem a, QuarantineItem b) =>
        a.Number == b.Number && string.Equals(a.ManifestPath, b.ManifestPath, StringComparison.OrdinalIgnoreCase);

    private static bool SameData(QuarantineItem a, QuarantineItem b, string key) =>
        string.Equals(a.Data.GetValueOrDefault(key), b.Data.GetValueOrDefault(key), StringComparison.OrdinalIgnoreCase);
}
