using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Quarantine;

public sealed partial class QuarantineSession
{
    /// <summary>
    /// F-039: the key with its whole tree into the quarantine — exported to registry\&lt;n&gt;.reg of the system volume, verified,
    /// then deleted. The token is checked only before the start; once started, the item runs to its outcome (read → copy → check → delete is
    /// indivisible, S-14). WITHOUT the content check: only tests of the mechanism; production code uses <see cref="QuarantineChecked"/>.
    /// </summary>
    /// <exception cref="ArgumentException">The hive root.</exception>
    internal Task<RegistryQuarantineResult> QuarantineKeyAsync(RegistryPath key, CancellationToken cancellationToken = default)
    {
        RequireKey(key);
        return Task.Run(() => RegistryQuarantine.Run(this, Registry, Files, _store.Environment, key, valueName: null), cancellationToken);
    }

    /// <summary>F-039: one value of the key ("" = default value); the key and its other values stay (S-08). Only tests, as above.</summary>
    /// <exception cref="ArgumentException">The hive root.</exception>
    internal Task<RegistryQuarantineResult> QuarantineValueAsync(RegistryPath key, string valueName, CancellationToken cancellationToken = default)
    {
        RequireKey(key);
        ArgumentNullException.ThrowIfNull(valueName);
        return Task.Run(() => RegistryQuarantine.Run(this, Registry, Files, _store.Environment, key, valueName), cancellationToken);
    }

    internal RegistryQuarantineResult QuarantineChecked(RegistryPath key, string? name, Func<RegistrySnapshot, bool> validate,
        IReadOnlyDictionary<string, string>? extra = null)
    {
        RequireKey(key);
        return RegistryQuarantine.Run(this, Registry, Files, _store.Environment, key, name, validate, extra);
    }

    private static void RequireKey(RegistryPath key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.IsHiveRoot)
        {
            throw new ArgumentException("A hive root is never an item.", nameof(key));
        }
    }
}
