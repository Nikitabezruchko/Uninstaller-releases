using Uninstaller.App.Localization;
using Uninstaller.Core.Programs;

namespace Uninstaller.App.Screens.Uninstall;

/// <summary>P-71 safety C4-2: the launcher's own uninstaller may delete the games installed with it, past our quarantine.</summary>
public sealed class LauncherWarning(ILocalizer l) : IUninstallWarningProvider
{
    public Task<string?> GetWarningAsync(InstalledProgram program, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(program);
        return Task.FromResult(program.IsLauncher ? l["Confirm.Warning.Launcher"] : null);
    }
}
