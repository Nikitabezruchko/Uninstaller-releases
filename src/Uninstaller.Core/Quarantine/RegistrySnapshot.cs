using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Quarantine;

/// <summary>One value of a snapshot: its stored name ("" = default value) and exact bytes.</summary>
public sealed record RegistrySnapshotValue(string Name, RegistryValueBytes Value);

/// <summary>One key of a snapshot: path relative to the root ("" = the root itself) and its values in snapshot order.</summary>
public sealed record RegistrySnapshotKey(string RelativePath, IReadOnlyList<RegistrySnapshotValue> Values);

/// <summary>
/// What F-039 FR-2 read: keys in pre-order, root first. <see cref="RootPhysicalSubKey"/> is the physical key (ADR-010) — the view is
/// already applied, so a .reg made from it names the physical key (ADR-004 p.6 ред. 4).
/// </summary>
public sealed record RegistrySnapshot(RegistryHive Hive, string RootPhysicalSubKey, IReadOnlyList<RegistrySnapshotKey> Keys)
{
    /// <summary>
    /// Same hive, root (ordinal ignore case), and the same sequence of keys (paths ordinal) with the same values (names ordinal,
    /// type, bytes) in the same order (FR-7).
    /// </summary>
    public bool ContentEquals(RegistrySnapshot other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (Hive != other.Hive || !RootPhysicalSubKey.Equals(other.RootPhysicalSubKey, StringComparison.OrdinalIgnoreCase)
            || Keys.Count != other.Keys.Count)
        {
            return false;
        }

        for (var i = 0; i < Keys.Count; i++)
        {
            var mine = Keys[i];
            var theirs = other.Keys[i];
            if (!mine.RelativePath.Equals(theirs.RelativePath, StringComparison.Ordinal) || mine.Values.Count != theirs.Values.Count)
            {
                return false;
            }

            for (var j = 0; j < mine.Values.Count; j++)
            {
                if (!mine.Values[j].Name.Equals(theirs.Values[j].Name, StringComparison.Ordinal) || mine.Values[j].Value != theirs.Values[j].Value)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>Full path of a key of the snapshot, physical, relative to the hive.</summary>
    public string SubKeyOf(RegistrySnapshotKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return key.RelativePath.Length == 0 ? RootPhysicalSubKey : RootPhysicalSubKey + "\\" + key.RelativePath;
    }
}
