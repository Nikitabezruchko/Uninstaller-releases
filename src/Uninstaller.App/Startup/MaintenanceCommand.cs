using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Shell;

namespace Uninstaller.App.Startup;

/// <summary>
/// F-090 FR-8: the service run of the uninstaller of the application. Removes the two keys of the Explorer menu item and nothing
/// else; no window, settings, journal or log, and no single instance check (the uninstaller holds that mutex).
/// </summary>
internal static class MaintenanceCommand
{
    public const string UnregisterShellArgument = "--unregister-shell";

    /// <summary>Exactly this one argument; anything else is a normal start.</summary>
    public static bool IsUnregisterShell(IReadOnlyList<string> args) => args is [UnregisterShellArgument];

    /// <summary>The exit code of the process. A failure leaves the keys where they are.</summary>
    public static int UnregisterShell(IRegistry registry, ILogger<ExplorerMenuRegistrar> log)
    {
        try
        {
            new ExplorerMenuRegistrar(registry, log).Remove();
            return 0;
        }
        catch (Exception)
        {
            return 1;
        }
    }
}
