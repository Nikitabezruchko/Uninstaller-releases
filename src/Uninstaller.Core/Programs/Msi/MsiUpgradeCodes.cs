using System.Collections.Frozen;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Programs.Msi;

/// <summary>
/// ProductCode → UpgradeCode(s) of Windows Installer (F-027 FR-9 c), read from
/// HKLM\SOFTWARE\Classes\Installer\UpgradeCodes and HKCU\Software\Microsoft\Installer\UpgradeCodes (64-bit view): every subkey is a
/// packed UpgradeCode, its value names are packed ProductCodes. Read-only. Codes are "{GUID}" upper case. A read error gives an
/// EMPTY map (fewer related records = conservative) and a log entry; a missing root key is simply empty.
/// </summary>
public sealed class MsiUpgradeCodes
{
    internal const string MachineRoot = @"SOFTWARE\Classes\Installer\UpgradeCodes";
    internal const string UserRoot = @"Software\Microsoft\Installer\UpgradeCodes";

    private readonly FrozenDictionary<string, string[]> _byProduct;

    private MsiUpgradeCodes(FrozenDictionary<string, string[]> byProduct) => _byProduct = byProduct;

    public static MsiUpgradeCodes Empty { get; } = new(FrozenDictionary<string, string[]>.Empty);

    public static MsiUpgradeCodes Read(IRegistry registry, ILogger log)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(log);
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            ReadHive(registry, RegistryHive.LocalMachine, MachineRoot, map);
            ReadHive(registry, RegistryHive.CurrentUser, UserRoot, map);
        }
        catch (SystemIoException e)
        {
            log.LogWarning(e, "MSI UpgradeCodes cannot be read ({Kind}): no record is related by UpgradeCode this time.", e.Kind);
            return Empty;
        }

        return new MsiUpgradeCodes(map.ToFrozenDictionary(p => p.Key, p => p.Value.ToArray(), StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>UpgradeCodes of the product ("{GUID}", any case); empty if unknown.</summary>
    public IReadOnlyList<string> Find(string productCode)
    {
        ArgumentNullException.ThrowIfNull(productCode);
        return _byProduct.TryGetValue(productCode, out var codes) ? codes : [];
    }

    /// <summary>Packed (32 hex digits) → "{GUID}" upper case; null if not a packed GUID.</summary>
    internal static string? Unpack(string packed) => PackedGuid.Unpack(packed);

    private static void ReadHive(IRegistry registry, RegistryHive hive, string root, Dictionary<string, List<string>> map)
    {
        IReadOnlyList<string> upgradeKeys;
        try
        {
            upgradeKeys = registry.GetSubKeyNames(hive, RegistryView.Registry64, root);
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
        {
            return;
        }

        foreach (var packedUpgrade in upgradeKeys)
        {
            if (Unpack(packedUpgrade) is not { } upgrade)
            {
                continue;
            }

            IReadOnlyList<string> products;
            try
            {
                products = registry.GetValueNames(hive, RegistryView.Registry64, root + @"\" + packedUpgrade);
            }
            catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
            {
                continue; // vanished meanwhile
            }

            foreach (var packedProduct in products)
            {
                if (Unpack(packedProduct) is not { } product)
                {
                    continue;
                }

                if (!map.TryGetValue(product, out var list))
                {
                    map[product] = list = [];
                }

                if (!list.Contains(upgrade, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(upgrade);
                }
            }
        }
    }
}
