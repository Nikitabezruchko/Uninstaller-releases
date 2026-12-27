using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Quarantine;

/// <summary>Registry metadata of a Planned line, as parsed back (design §3.5).</summary>
/// <param name="PhysicalSubKey">The physical key (ADR-010), relative to the hive.</param>
/// <param name="View">The view the finding was addressed through (display and restore only; access is always physical).</param>
/// <param name="Sid">HKCU: the SID of the user whose hive it is.</param>
internal sealed record RegistryItemInfo(RegistryHive Hive, RegistryView View, string PhysicalSubKey, string? Sid);

/// <summary>
/// The "data" of a Planned registry item (F-039 FR-5, ADR-004 p.6): hive "HKLM"|"HKCU", view "32"|"64", key — the physical subkey,
/// sid — for HKCU. Parsing is strict: a manifest is never trusted to send a check elsewhere (P-13 safety О-5).
/// </summary>
internal static class RegistryItemData
{
    public const string HiveKey = "hive";
    public const string ViewKey = "view";
    public const string KeyKey = "key";
    public const string SidKey = "sid";

    public static IReadOnlyDictionary<string, string> Encode(RegistryPath path, string? currentUserSid)
    {
        var data = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [HiveKey] = HiveCode(path.Hive),
            [ViewKey] = path.OriginalView == RegistryView.Registry32 ? "32" : "64",
            [KeyKey] = path.PhysicalSubKey,
        };
        if (path.Hive == RegistryHive.CurrentUser && currentUserSid is not null)
        {
            data[SidKey] = currentUserSid;
        }

        return data;
    }

    /// <summary>"HKLM\…" — the Source of a Planned registry item.</summary>
    public static string Source(RegistryHive hive, string physicalSubKey) => HiveCode(hive) + "\\" + physicalSubKey;

    /// <summary>Null unless every field is well-formed: known hive and view, a non-empty key whose physical form is itself, no
    /// empty, "." or ".." segment, a SID for HKCU.</summary>
    public static RegistryItemInfo? TryDecode(IReadOnlyDictionary<string, string> data)
    {
        if (!data.TryGetValue(HiveKey, out var hiveCode) || !data.TryGetValue(ViewKey, out var viewCode) || !data.TryGetValue(KeyKey, out var key))
        {
            return null;
        }

        RegistryHive? hive = hiveCode switch
        {
            "HKLM" => RegistryHive.LocalMachine,
            "HKCU" => RegistryHive.CurrentUser,
            _ => null,
        };
        RegistryView? view = viewCode switch
        {
            "64" => RegistryView.Registry64,
            "32" => RegistryView.Registry32,
            _ => null,
        };
        if (hive is null || view is null || key.Length == 0 || key.Length > PathNormalizer.MaxPathLength
            || !RegistrySnapshotReader.IsRepresentable(key) || key.Split('\\').Any(s => s.Length == 0 || s is "." or ".."))
        {
            return null;
        }

        // The stored key is physical: addressed through the 64-bit view it must map to itself (ADR-009 p.8).
        if (!RegistryViewMapping.ToPhysical(hive.Value, RegistryView.Registry64, key).Equals(key, StringComparison.Ordinal))
        {
            return null;
        }

        string? sid = null;
        if (hive == RegistryHive.CurrentUser && (!data.TryGetValue(SidKey, out sid) || sid.Length == 0))
        {
            return null;
        }

        return new RegistryItemInfo(hive.Value, view.Value, key, sid);
    }

    private static string HiveCode(RegistryHive hive) => hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU";
}
