using Microsoft.Extensions.Logging.Abstractions;
using Uninstaller.App.Localization;
using Uninstaller.App.SettingsWindow;
using Uninstaller.App.Tests.Localization;
using Uninstaller.App.Tests.Screens.Programs;
using Uninstaller.App.Theming;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Storage;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;
using NSubstitute;

namespace Uninstaller.App.Tests.SettingsWindow;

/// <summary>F-062 AC-9, AC-12: the real <see cref="SettingsStore"/> on the fake file system, with the real theme and language services.</summary>
[Collection(CultureCollection.Name)]
public sealed class SettingsStoreIntegrationTests : IDisposable
{
    private const string Root = @"C:\ProgramData\Uninstaller";
    private readonly CultureScope _culture = new();

    private sealed class Surface : IThemeSurface
    {
        public List<bool> Shown { get; } = [];

        public void Show(bool light) => Shown.Add(light);
    }

    private sealed class NoSystemTheme : ISystemTheme
    {
        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public bool? AppsUseLightTheme() => null;
    }

    public void Dispose() => _culture.Dispose();

    [Fact]
    public async Task ChangesInTheWindow_ApplyAtOnce_OpenWindowTranslated_PreviousFoldersMerged_AC9_AC12()
    {
        var ct = TestContext.Current.CancellationToken;
        var system = FakeSystem.CreateDefault();
        system.FileSystem.CreateNewProtectedDirectory(Root, grantUsersRead: true);
        system.FileSystem.AddFile(Root + @"\settings.json",
            """{"theme":"Dark","language":"en","quarantineFolder":"C:\\$UninstallerQuarantine","previousQuarantineFolders":["C:\\Q1"]}""");
        system.FileSystem.AddDirectory(@"C:\Parent");
        var clock = TestClock.Create();
        var data = new DataDirectory(system.FileSystem, system.Environment, clock, NullLogger<DataDirectory>.Instance);
        var store = new SettingsStore(system.FileSystem, system.Environment, data, clock, NullLogger<SettingsStore>.Instance);
        await store.LoadAsync(ct);

        var localization = ProgramTestData.Localizer(AppLanguage.En);
        var surface = new Surface();
        using var theme = new ThemeService(store, new NoSystemTheme(), surface, action => action());
        using var language = new LanguageSync(store, localization, action => action());
        var events = new List<SettingsChangedEventArgs>();
        store.Changed += (_, e) => events.Add(e);

        var guard = Substitute.For<ISafetyGuard>();
        guard.ValidateQuarantineFolder(Arg.Any<string>()).Returns(new SafetyVerdict { IsAllowed = true });
        var operations = new FakeOperations();
        var saver = new SettingsSaver(store, operations, localization);
        var checker = new QuarantineFolderChecker(guard, system.FileSystem, localization);
        var form = new SettingsFormViewModel(store, localization, operations, new FakePicker(), system.Environment, saver, checker);
        var window = new SettingsDialogViewModel(form, localization);
        var englishTitle = window.Title;
        var englishUnit = form.ThresholdUnits[1].Label;

        form.Theme = AppTheme.Light;
        await form.Pending;
        form.Language = AppLanguage.Ru;
        await form.Pending;

        Assert.Equal(2, events.Count);
        Assert.True(theme.IsLight);
        Assert.Equal("ru-RU", localization.Culture.Name);
        Assert.NotEqual(englishTitle, window.Title);
        Assert.NotEqual(englishUnit, form.ThresholdUnits[1].Label);
        Assert.Equal(localization["Settings.Unit.Gb"], form.ThresholdUnits[1].Label);

        Assert.True(await form.ApplyFolderAsync(@"C:\Parent\Q2"));

        Assert.Equal(@"C:\Parent\Q2", store.Current.QuarantineFolder);
        Assert.Equal([@"C:\Q1", @"C:\$UninstallerQuarantine"], store.Current.PreviousQuarantineFolders);
        Assert.Contains("2", form.PreviousFoldersHint, StringComparison.Ordinal);
    }
}
