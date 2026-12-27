using NSubstitute;
using Uninstaller.App.Tests.SettingsWindow;
using Uninstaller.App.Theming;
using Uninstaller.Core.Settings;

namespace Uninstaller.App.Tests.Themes;

/// <summary>The light/dark button of the window.</summary>
public sealed class ThemeSwitchButtonTests
{
    [Theory]
    [InlineData(true, AppTheme.Dark)]
    [InlineData(false, AppTheme.Light)]
    public async Task Toggle_SavesTheOppositeOfWhatIsShown(bool isLight, AppTheme expected)
    {
        AppSettings? saved = null;
        var store = Substitute.For<ISettingsStore>();
        store.UpdateAsync(Arg.Any<Func<AppSettings, AppSettings>>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            saved = call.Arg<Func<AppSettings, AppSettings>>()(new AppSettings { QuarantineFolder = SettingsRig.Folder });
            return SettingsSaveResult.Saved;
        });

        await new ThemeSwitch(store) { IsLight = isLight }.ToggleCommand.ExecuteAsync(null);

        Assert.Equal(expected, saved?.Theme);
    }
}
