using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Settings;

namespace Uninstaller.App.Theming;

/// <summary>
/// The light/dark button of the main window. It saves the opposite of what is on screen as
/// the theme setting; <see cref="ThemeService"/> then shows it, so a failed save leaves the theme as it was.
/// </summary>
public sealed partial class ThemeSwitch(ISettingsStore settings, ILogger<ThemeSwitch>? log = null) : ObservableObject
{
    /// <summary>What is on screen now; set by the owner of <see cref="ThemeService"/>.</summary>
    [ObservableProperty]
    private bool _isLight;


    [RelayCommand]
    private async Task ToggleAsync()
    {
        var next = IsLight ? AppTheme.Dark : AppTheme.Light;
        try
        {
            var result = await settings.UpdateAsync(current => current with { Theme = next }).ConfigureAwait(true);
            if (result != SettingsSaveResult.Saved)
            {
                log?.LogWarning("The theme was not saved: {Result}.", result);
            }
        }
        catch (Exception e)
        {
            log?.LogError(e, "The theme could not be saved.");
        }
    }
}
