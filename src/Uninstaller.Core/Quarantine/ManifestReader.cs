using Uninstaller.Core.Storage;

namespace Uninstaller.Core.Quarantine;

/// <summary>What one manifest says (design §4.5). Diagnostics are returned, the caller logs them.</summary>
/// <param name="Part">The part with its flags and items (no items for an incompatible version).</param>
/// <param name="Header">The header (also for a newer schema when its fields are readable), or null.</param>
/// <param name="DamagedLines">Numbers of unreadable lines (not the cut last one).</param>
/// <param name="IgnoredLines">Numbers of readable lines that were skipped: outcome without Planned, repeated Planned or header,
/// a line of an unknown kind.</param>
/// <param name="RejectedSlotLines">Numbers of Planned lines whose slot is not of the layout form; their items have no slot.</param>
internal sealed record ManifestReadResult(
    QuarantinePart Part,
    QuarantineHeader? Header,
    IReadOnlyList<int> DamagedLines,
    IReadOnlyList<int> IgnoredLines,
    IReadOnlyList<int> RejectedSlotLines);

/// <summary>FR-11, FR-12: folds a manifest into items and their states, tolerant to cuts and damage.</summary>
internal static class ManifestReader
{
    public static ManifestReadResult Read(ReadOnlyMemory<byte> content, Guid operationId, string rootPath, string manifestPath)
    {
        var flags = QuarantineRecordFlags.None;
        var damaged = new List<int>();
        var ignored = new List<int>();
        var rejectedSlots = new List<int>();
        QuarantineHeader? header = null;
        var firstReadable = true;
        var planned = new Dictionary<int, PlannedLine>();
        var order = new List<int>();
        var last = new Dictionary<int, OutcomeLine>();

        foreach (var line in JsonLines.Split(content))
        {
            var decoded = ManifestCodec.TryDecode(line.Bytes.Span);
            if (decoded is null)
            {
                // FR-12: the cut last line, or a cut line terminated afterwards (a record whose write never completed), is no damage.
                if (line.IsTerminated && !JsonLines.IsCutShort(line.Bytes.Span))
                {
                    damaged.Add(line.Number);
                    flags |= QuarantineRecordFlags.Damaged;
                }

                continue;
            }

            if (firstReadable)
            {
                firstReadable = false;
                if (decoded is HeaderLine { Header: var h } && h.OperationId == operationId)
                {
                    header = h;
                    if (h.SchemaVersion > ManifestCodec.SchemaVersion)
                    {
                        flags |= QuarantineRecordFlags.IncompatibleVersion;
                    }

                    continue;
                }

                if (decoded is IncompatibleHeaderLine)
                {
                    flags |= QuarantineRecordFlags.IncompatibleVersion;
                    continue;
                }

                flags |= QuarantineRecordFlags.NoHeader;
            }

            if (flags.HasFlag(QuarantineRecordFlags.IncompatibleVersion))
            {
                // Items of a newer schema are not interpreted.
                continue;
            }

            switch (decoded)
            {
                case PlannedLine p when !planned.ContainsKey(p.Item):
                    if (p.Slot is { } slot && !QuarantineLayout.IsValidSlot(slot))
                    {
                        // Review R1-3: a slot outside the record folder is never used — the item is as if without a slot.
                        rejectedSlots.Add(line.Number);
                        p = p with { Slot = null };
                    }

                    planned[p.Item] = p;
                    order.Add(p.Item);
                    break;
                // P-94: Dismissed ends only a restored item; anywhere else it is ignored (the item keeps its state).
                case OutcomeLine { Outcome: QuarantineOutcome.Dismissed } o when last.GetValueOrDefault(o.Item)?.Outcome != QuarantineOutcome.Restored:
                    ignored.Add(line.Number);
                    break;
                case OutcomeLine o when planned.ContainsKey(o.Item):
                    last[o.Item] = o;
                    break;
                case UntrustedLine:
                    flags |= QuarantineRecordFlags.Untrusted;
                    break;
                default:
                    ignored.Add(line.Number);
                    break;
            }
        }

        if (firstReadable)
        {
            // Nothing readable at all.
            flags |= QuarantineRecordFlags.NoHeader;
        }

        foreach (var group in planned.Values.Where(p => p.Slot is not null).GroupBy(p => p.Slot).Where(g => g.Count() > 1))
        {
            foreach (var duplicate in group)
            {
                planned[duplicate.Item] = duplicate with { Slot = null };
            }
        }

        var items = order.Select(i => ToItem(planned[i], last.GetValueOrDefault(i), operationId, rootPath, manifestPath)).ToList();
        return new ManifestReadResult(new QuarantinePart(rootPath, manifestPath, flags, items) { Header = header }, header, damaged, ignored, rejectedSlots);
    }

    public static QuarantineItemState StateOf(QuarantineOutcome? outcome) => outcome switch
    {
        null => QuarantineItemState.Incomplete,
        QuarantineOutcome.Moved => QuarantineItemState.InQuarantine,
        QuarantineOutcome.PendingReboot => QuarantineItemState.PendingReboot,
        QuarantineOutcome.Failed => QuarantineItemState.Failed,
        QuarantineOutcome.DeletedPermanently => QuarantineItemState.DeletedPermanently,
        QuarantineOutcome.PartiallyDeleted => QuarantineItemState.PartiallyDeleted,
        QuarantineOutcome.Restored => QuarantineItemState.Restored,
        QuarantineOutcome.Purged => QuarantineItemState.Purged,
        QuarantineOutcome.Dismissed => QuarantineItemState.Dismissed,
        _ => QuarantineItemState.Incomplete,
    };

    private static QuarantineItem ToItem(PlannedLine p, OutcomeLine? outcome, Guid operationId, string rootPath, string manifestPath) =>
        new(
            operationId,
            p.Item,
            manifestPath,
            rootPath,
            p.Kind,
            p.KindCode,
            p.Source,
            p.ValueName,
            p.VolumeId,
            p.Attributes,
            p.SizeBytes,
            p.Slot,
            p.Data,
            StateOf(outcome?.Outcome),
            outcome?.Reason,
            outcome?.ActualPath)
        {
            RestoreProof = outcome?.Proof,
        };
}
