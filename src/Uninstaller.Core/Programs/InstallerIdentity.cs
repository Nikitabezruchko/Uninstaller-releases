using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs.Registry;

namespace Uninstaller.Core.Programs;

/// <summary>
/// F-090 FR-9 (ADR-017): the registration the installer of this application writes. The one predicate behind the catalog filter,
/// the refusal of the uninstall scenarios and the safety rule of the key; names and publishers are never compared.
/// </summary>
public static class InstallerIdentity
{
    /// <summary>Never changes: upgrades, the downgrade check and the hidden own entry depend on it.</summary>
    public const string AppId = "{C3A9F1D6-7E24-4B8A-9F5C-2A6D8E1B4C70}";

    public const string UninstallKeyName = AppId + "_is1";

    private static readonly UninstallKeyOrigin Origin = new(RegistryHive.LocalMachine, RegistryView.Registry64, UninstallKeyName);
    private static readonly string[] Segments = Origin.PhysicalPath.Split('\\')[1..];

    /// <summary>HKLM, the 64-bit view and the exact key name (ignoring case).</summary>
    public static bool IsOwnEntry(RegistryHive hive, RegistryView view, string keyName) =>
        hive == RegistryHive.LocalMachine && view == RegistryView.Registry64
        && UninstallKeyName.Equals(keyName, StringComparison.OrdinalIgnoreCase);

    /// <summary>The program carries the own key among its linked keys, or its id is that of the own entry.</summary>
    public static bool IsOwn(InstalledProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);
        return (!program.LinkedKeys.IsDefault && program.LinkedKeys.Contains(Origin.PhysicalPath, StringComparer.OrdinalIgnoreCase))
            || program.Id.Value.Equals(ProgramIds.Registry(Origin).Value, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The own key or anything below it, by physical path (S-04).</summary>
    internal static bool Covers(RegistryPath key) =>
        key.Hive == RegistryHive.LocalMachine && key.Segments.Count >= Segments.Length
        && Segments.SequenceEqual(key.Segments.Take(Segments.Length), StringComparer.OrdinalIgnoreCase);
}
