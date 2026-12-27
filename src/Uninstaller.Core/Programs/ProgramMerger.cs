using System.Collections.Immutable;

namespace Uninstaller.Core.Programs;

/// <summary>
/// Pure merge of source records (F-017 FR-3…FR-5). Records are merged ONLY by an explicit <see cref="ProgramRecord.MergeKey"/>;
/// equal names, publishers or versions never merge anything.
/// </summary>
internal static class ProgramMerger
{
    public static ImmutableArray<InstalledProgram> Merge(IEnumerable<ProgramRecord> records)
    {
        var result = new Dictionary<string, InstalledProgram>(StringComparer.Ordinal);
        var groups = new Dictionary<string, List<ProgramRecord>>(StringComparer.Ordinal);
        var singles = new List<ProgramRecord>();
        var list = records as IReadOnlyList<ProgramRecord> ?? [.. records];
        var links = ResolveLinks(list);
        foreach (var record in list)
        {
            if ((links.GetValueOrDefault(record.Id.Value) ?? record.MergeKey) is { Length: > 0 } key)
            {
                if (!groups.TryGetValue(key, out var group))
                {
                    groups[key] = group = [];
                }

                group.Add(record);
            }
            else
            {
                singles.Add(record);
            }
        }

        foreach (var program in groups.Values.Select(MergeGroup).Concat(singles.Select(r => MergeGroup([r]))))
        {
            // Ids are unique by contract; if a source breaks it the first one (stable order below) wins instead of throwing.
            result.TryAdd(program.Id.Value, program);
        }

        return [.. result.Values.OrderBy(p => p.Id.Value, StringComparer.Ordinal)];
    }

    /// <summary>F-068 FR-2: explicit links (<see cref="ProgramRecord.MergeWith"/>) as synthetic group keys by record id. A target is linked
    /// only if it exists, has no merge key of its own, declares no links itself and is claimed by exactly one record (fail-closed).</summary>
    private static Dictionary<string, string> ResolveLinks(IReadOnlyList<ProgramRecord> records)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!records.Any(r => !r.MergeWith.IsDefaultOrEmpty))
        {
            return result;
        }

        var byId = new Dictionary<string, ProgramRecord>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            byId.TryAdd(record.Id.Value, record);
        }

        var claims = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var record in records.Where(r => !r.MergeWith.IsDefaultOrEmpty))
        {
            foreach (var id in record.MergeWith.Select(i => i.Value).Distinct(StringComparer.Ordinal))
            {
                claims[id] = claims.GetValueOrDefault(id) + 1;
            }
        }

        foreach (var record in records.Where(r => !r.MergeWith.IsDefaultOrEmpty))
        {
            var targets = record.MergeWith.Select(i => i.Value).Distinct(StringComparer.Ordinal)
                .Where(id => claims[id] == 1 && id != record.Id.Value && byId.TryGetValue(id, out var t)
                    && (t.MergeKey is null || IsMsiKey(t.MergeKey)) && t.MergeWith.IsDefaultOrEmpty && t.SourceId != record.SourceId)
                .ToList();
            // An Uninstall entry of an MSI product (a GUID key name) already has the group key "msi:{GUID}": the record joins THAT group (P-51 R1-2).
            // Targets with different MSI keys are ambiguous: nothing is merged (fail-closed).
            var msiKeys = targets.Select(id => byId[id].MergeKey).Where(k => k is not null).Distinct(StringComparer.Ordinal).ToList();
            if (targets.Count == 0 || msiKeys.Count > 1)
            {
                continue;
            }

            var key = msiKeys.Count == 1 ? msiKeys[0]! : "link:" + record.Id.Value;
            foreach (var id in targets)
            {
                result[id] = key;
            }

            result[record.Id.Value] = key;
        }

        return result;
    }

    private static bool IsMsiKey(string key) => key.StartsWith("msi:", StringComparison.Ordinal);

    private static InstalledProgram MergeGroup(List<ProgramRecord> group)
    {
        var ordered = group.OrderBy(r => r.Priority).ThenBy(r => r.Id.Value, StringComparer.Ordinal).ToList();
        var primary = ordered[0];
        var data = primary.Data;
        for (var i = 1; i < ordered.Count; i++)
        {
            data = data.FillFrom(ordered[i].Data);
        }

        var keys = ordered.SelectMany(r => r.KeyPaths.IsDefault ? [] : r.KeyPaths).Distinct(StringComparer.OrdinalIgnoreCase).ToImmutableArray();
        var name = data.DisplayName ?? data.KeyName ?? primary.Id.Value;
        return new InstalledProgram(primary.Id, name, primary.SourceId, data, keys, ProgramTraits.None, InstallPathState.NoPaths)
        {
            Registrations = [.. ordered.Select(r => r.Data)],
        };
    }
}
