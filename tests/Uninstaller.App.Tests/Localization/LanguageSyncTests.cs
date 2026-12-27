using System.Resources;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Uninstaller.App.Localization;
using Uninstaller.Core.Settings;

namespace Uninstaller.App.Tests.Localization;

/// <summary>F-006 FR-4, AC-2: a saved language change reaches the localizer through the posted action.</summary>
[Collection(CultureCollection.Name)]
public sealed class LanguageSyncTests : IDisposable
{
    private static readonly AppSettings Russian = new() { Language = AppLanguage.Ru, QuarantineFolder = @"C:\$UninstallerQuarantine" };
    private readonly CultureScope _culture = new();
    private readonly ISettingsStore _store = Substitute.For<ISettingsStore>();
    private readonly LocalizationService _localization =
        new(new ResourceManager("Uninstaller.App.Localization.Strings", typeof(LocalizationService).Assembly), NullLogger.Instance);

    public void Dispose() => _culture.Dispose();

    [Fact]
    public void LanguageSavedAsEnglish_AllStringsRefreshed_EnglishCulture_AC2()
    {
        _localization.Apply(AppLanguage.Ru);
        var posted = 0;
        using var sync = new LanguageSync(_store, _localization, action =>
        {
            posted++;
            action();
        });
        var changed = new List<string?>();
        _localization.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        Assert.Equal("Деинсталлятор", _localization["MainWindow.Title"]);

        _store.Changed += Raise.EventWith(_store, new SettingsChangedEventArgs(Russian, Russian with { Language = AppLanguage.En }));

        Assert.Equal(1, posted);
        Assert.Contains("Item[]", changed);
        Assert.Equal("Uninstaller", _localization["MainWindow.Title"]);
        Assert.Equal("en-US", _localization.Culture.Name);
    }

    [Fact]
    public void OtherSettingChanged_LanguageNotReapplied()
    {
        var posted = 0;
        using var sync = new LanguageSync(_store, _localization, _ => posted++);

        _store.Changed += Raise.EventWith(_store, new SettingsChangedEventArgs(Russian, Russian with { Theme = AppTheme.Light }));

        Assert.Equal(0, posted);
    }

    [Fact]
    public void Disposed_Unsubscribed()
    {
        var posted = 0;
        var sync = new LanguageSync(_store, _localization, _ => posted++);
        sync.Dispose();

        _store.Changed += Raise.EventWith(_store, new SettingsChangedEventArgs(Russian, Russian with { Language = AppLanguage.En }));

        Assert.Equal(0, posted);
    }
}
