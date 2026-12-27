using System.Globalization;
using System.Windows;
using Uninstaller.App.Localization;
using Uninstaller.Core.Settings;

namespace Uninstaller.App.Startup;

/// <summary>
/// The only system MessageBox in the application: the second instance (and a failed start) have no main window and no
/// settings. The language is that of Windows; settings are not read.
/// </summary>
public sealed class SystemStartupMessages : IStartupMessages
{
    public void ShowLaunchBlocked() => Show(l => l["Startup.LaunchBlocked"], MessageBoxImage.Information);

    public void ShowStartupFailure(string logsPath) => Show(l => l.Format("Startup.Failure", logsPath), MessageBoxImage.Error);

    public void ShowRequestNotSent() => Show(l => l["Startup.RequestNotSent"], MessageBoxImage.Warning);

    private static void Show(Func<LocalizationService, string> text, MessageBoxImage icon)
    {
        var localizer = LocalizationService.Shared;
        localizer.Apply(AppLanguages.ForCulture(CultureInfo.CurrentUICulture.Name));
        MessageBox.Show(text(localizer), localizer["MainWindow.Title"], MessageBoxButton.OK, icon);
    }
}
