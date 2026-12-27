using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Shell;

/// <summary>What the menu item shows and starts.</summary>
public sealed record ExplorerMenuSpec(string ExecutablePath, string Text);

/// <summary>
/// F-078 FR-1/FR-2, SAFETY S-12 "own keys of the application": writes and deletes exactly the two keys of
/// <see cref="ExplorerMenuKeys"/> in the HKCU of the process. No path or name is a parameter; parents and neighbours are never
/// touched; a foreign registry link on the way makes the call fail (S-13). The users are <c>ExplorerMenuSync</c> of the App and, for
/// <see cref="Remove"/> only, <c>MaintenanceCommand</c> (the uninstaller of the application, F-090 FR-8).
/// </summary>
public sealed class ExplorerMenuRegistrar(IRegistry registry, ILogger<ExplorerMenuRegistrar> log)
{
    /// <summary>Creates or repairs only the values that differ.</summary>
    /// <exception cref="SystemIoException">A link on the way, access denied, …</exception>
    public void Apply(ExplorerMenuSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        foreach (var key in ExplorerMenuKeys.All)
        {
            Ensure(key, "MUIVerb", spec.Text);
            Ensure(key, "Icon", $"\"{spec.ExecutablePath}\",0");
            Ensure(key, "MultiSelectModel", "Single");
            Ensure(key + @"\command", string.Empty, $"\"{spec.ExecutablePath}\" --uninstall \"%1\"");
        }
    }

    /// <summary>Deletes the two own keys (with their subkeys) when they exist.</summary>
    /// <exception cref="SystemIoException">A link on the way, access denied, …</exception>
    public void Remove()
    {
        foreach (var key in ExplorerMenuKeys.All)
        {
            if (registry.GetKeyInfo(ExplorerMenuKeys.Hive, ExplorerMenuKeys.View, key) is not { } info)
            {
                continue;
            }

            if (info.IsLink)
            {
                log.LogWarning("Explorer menu: {Key} is a registry link; it is left as it is (S-13).", key);
                continue;
            }

            registry.DeleteKeyTree(ExplorerMenuKeys.Hive, ExplorerMenuKeys.View, key);
            log.LogInformation("Explorer menu: deleted HKCU\\{Key}.", key);
        }
    }

    private void Ensure(string key, string name, string data)
    {
        var current = registry.GetValue(ExplorerMenuKeys.Hive, ExplorerMenuKeys.View, key, name);
        var wanted = RegistryValue.String(data);
        if (current is not null && current.Equals(wanted))
        {
            return;
        }

        registry.CreateKey(ExplorerMenuKeys.Hive, ExplorerMenuKeys.View, key);
        registry.SetValue(ExplorerMenuKeys.Hive, ExplorerMenuKeys.View, key, name, wanted);
        log.LogInformation("Explorer menu: written HKCU\\{Key}, value \"{Name}\".", key, name);
    }
}
