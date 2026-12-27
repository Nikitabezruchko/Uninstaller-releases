namespace Uninstaller.Core.Abstractions;

/// <summary>
/// Synchronous registry primitives (ADR-002). Every call names hive AND view explicitly — there is no overload without them (AC-4).
/// subKey: relative to the hive root, '\' separated, no leading/trailing '\', no empty segments; "" = hive root (read-only use).
/// Key and value names are case-insensitive (ordinal); enumeration returns names in their stored case.
/// Point reads of something missing return false/null; enumerations and mutations of something missing throw NotFound.
/// Implementations are thread-safe. No safety checks here (ADR-001 p.6) — SafetyGuard decides.
/// View → physical key mapping: <see cref="RegistryViewMapping.ToPhysical"/> (the single definition, ADR-009 p.8).
///
/// Registry links (S-04, S-08, ADR-009 p.6). subKey is walked segment by segment:
/// - System links (RegistrySystemLinks.IsSystemLink) are transparent: followed to their target in every position and by every
///   operation, except DeleteKeyTree whose subKey itself is a System link — WrongEntryType.
/// - Foreign links are never followed by any operation, queries included: in an intermediate segment — LinkInPath;
///   as the last segment — KeyExists returns true (even if dangling), GetKeyInfo describes it, DeleteKeyTree deletes the link
///   itself (target untouched), GetSubKeyNames/GetValueNames/GetValue/CreateKey/SetValue/DeleteValue — WrongEntryType.
/// - Enumeration lists link keys by name like any other subkey.
/// - A key shared by both views (WOW64 shared keys, most of SOFTWARE\Classes) is ONE physical key: a change through one view is
///   visible in the other. Never treat the 32- and 64-bit copies as different objects without checking (F-007 FR-19).
/// </summary>
public interface IRegistry
{
    /// <summary>Create missing ancestors and the leaf. False if the leaf already exists.</summary>
    bool TryCreateKey(RegistryHive hive, RegistryView view, string subKey);

    /// <summary>Optional grouping for value writes. Null means each call commits immediately.</summary>
    IRegistryBatch? BeginValueBatch(RegistryHive hive, RegistryView view) => null;

    /// <summary>Atomically create, never replace, a value of an existing key. False when occupied.</summary>
    bool TryCreateValue(RegistryHive hive, RegistryView view, string subKey, string name, RegistryValueBytes bytes, IRegistryBatch? batch = null);

    /// <summary>True if the key exists, even when it cannot be read; false only if it does not exist.</summary>
    /// <exception cref="SystemIoException">LinkInPath, AccessDenied (an intermediate key cannot be read, so whether it is a link
    /// cannot be told), Other.</exception>
    bool KeyExists(RegistryHive hive, RegistryView view, string subKey);

    /// <summary>The key itself (last segment described, not followed — also for a System link), or null if it does not exist.</summary>
    /// <exception cref="SystemIoException">AccessDenied, LinkInPath, Other.</exception>
    RegistryKeyInfo? GetKeyInfo(RegistryHive hive, RegistryView view, string subKey);

    /// <exception cref="SystemIoException">NotFound, AccessDenied, WrongEntryType, LinkInPath, Other.</exception>
    IReadOnlyList<string> GetSubKeyNames(RegistryHive hive, RegistryView view, string subKey);

    /// <summary>Includes "" when the default value is set.</summary>
    /// <exception cref="SystemIoException">NotFound, AccessDenied, WrongEntryType, LinkInPath, Other.</exception>
    IReadOnlyList<string> GetValueNames(RegistryHive hive, RegistryView view, string subKey);

    /// <summary>valueName "" = default value. Null when the key or the value does not exist. REG_EXPAND_SZ is returned unexpanded.</summary>
    /// <exception cref="SystemIoException">AccessDenied, WrongEntryType, LinkInPath, Other.</exception>
    RegistryValue? GetValue(RegistryHive hive, RegistryView view, string subKey, string valueName);

    /// <summary>The values of the key whose names are <paramref name="wanted"/>: exactly <see cref="GetValueNames"/> and then
    /// <see cref="GetValue"/> for each such name, but the key may be opened once - for searches over tens of thousands of keys.
    /// A value that disappeared meanwhile is left out.</summary>
    /// <exception cref="SystemIoException">NotFound, AccessDenied, WrongEntryType, LinkInPath, Other.</exception>
    IReadOnlyList<(string Name, RegistryValue Value)> GetValues(RegistryHive hive, RegistryView view, string subKey, Func<string, bool> wanted)
    {
        ArgumentNullException.ThrowIfNull(wanted);
        var result = new List<(string, RegistryValue)>();
        foreach (var name in GetValueNames(hive, view, subKey))
        {
            if (wanted(name) && GetValue(hive, view, subKey, name) is { } value)
            {
                result.Add((name, value));
            }
        }

        return result;
    }

    /// <summary>The exact stored type code and bytes (F-039: lossless copies). Null when the key or the value does not exist.
    /// Same link rules as GetValue.</summary>
    /// <exception cref="SystemIoException">AccessDenied, WrongEntryType, LinkInPath, Other.</exception>
    RegistryValueBytes? GetValueBytes(RegistryHive hive, RegistryView view, string subKey, string valueName);

    /// <summary>
    /// Whether the key ITSELF (last segment not followed) can be opened with the rights of the action: DeleteKey —
    /// DELETE|KEY_ENUMERATE_SUB_KEYS|KEY_QUERY_VALUE (as the tree deleter opens it); WriteValues — KEY_SET_VALUE. False only on
    /// AccessDenied ("no" ≠ "don't know", ADR-009 p.2). Changes nothing. subKey must be non-empty (ArgumentException).
    /// </summary>
    /// <exception cref="SystemIoException">NotFound, WrongEntryType (System link), LinkInPath, Other.</exception>
    bool HasAccess(RegistryHive hive, RegistryView view, string subKey, RegistryAccess access);

    // ---- mutating; subKey must be non-empty (ArgumentException) ----

    /// <summary>Creates the key and missing intermediate keys. Idempotent.</summary>
    /// <exception cref="SystemIoException">AccessDenied, WrongEntryType, LinkInPath, Other.</exception>
    void CreateKey(RegistryHive hive, RegistryView view, string subKey);

    /// <summary>Writes the value with value.Type (raw types included — F-040 restore). The key must exist (NotFound).</summary>
    /// <exception cref="SystemIoException">NotFound, AccessDenied, WrongEntryType, LinkInPath, Other.</exception>
    void SetValue(RegistryHive hive, RegistryView view, string subKey, string valueName, RegistryValue value);

    /// <summary>Deletes one value. Missing key or value — NotFound.</summary>
    /// <exception cref="SystemIoException">NotFound, AccessDenied, WrongEntryType, LinkInPath, Other.</exception>
    void DeleteValue(RegistryHive hive, RegistryView view, string subKey, string valueName);

    /// <summary>
    /// Deletes the PHYSICAL key with all subkeys and values. Never follows links: a link inside the tree (System or Foreign) is
    /// deleted as a link, its target untouched; subKey itself being a Foreign link — only the link is deleted; a System link —
    /// WrongEntryType. Missing — NotFound. Not atomic on real Windows: on AccessDenied part of the tree may already be gone
    /// (export first — F-039).
    /// </summary>
    /// <exception cref="SystemIoException">NotFound, AccessDenied, WrongEntryType, LinkInPath, Other.</exception>
    void DeleteKeyTree(RegistryHive hive, RegistryView view, string subKey);
}

/// <summary>Uncommitted values are discarded on disposal. Keys are always created separately.</summary>
public interface IRegistryBatch : IDisposable
{
    void Commit();
}
