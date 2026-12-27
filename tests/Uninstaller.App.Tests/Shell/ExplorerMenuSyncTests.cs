using NSubstitute;
using Uninstaller.App.Localization;
using Uninstaller.App.Shell;
using Uninstaller.App.Startup;
using Uninstaller.App.Tests.Screens.Programs;
using Uninstaller.App.Tests.Ui;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Shell;
using Uninstaller.Platform.Instance;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.App.Tests.Shell;

/// <summary>F-078 FR-2 and design "whose HKCU" on the fake registry (S-17).</summary>
public sealed class ExplorerMenuSyncTests
{
    private const string Command = @"Software\Classes\SystemFileAssociations\.exe\shell\Uninstaller.6F1D2C3A.Uninstall\command";

    private readonly FakeRegistry _registry = new();
    private readonly ISettingsStore _settings = Substitute.For<ISettingsStore>();
    private readonly ManualDispatcher _ui = new();
    private readonly LocalizationService _localizer = ProgramTestData.Localizer(AppLanguage.Ru);

    private ExplorerMenuSync Sync(SessionAccountMatch account, bool enabled)
    {
        Set(enabled);
        return new ExplorerMenuSync(new ExplorerMenuRegistrar(_registry, new ListLogger<ExplorerMenuRegistrar>()), _settings,
            _localizer, new SessionAccountState(_ => Task.FromResult(account)), _ui,
            () => @"C:\App\u.exe", new ListLogger<ExplorerMenuSync>());
    }

    private void Set(bool enabled) =>
        _settings.Current.Returns(new AppSettings { QuarantineFolder = @"C:\$UninstallerQuarantine", ExplorerMenuEnabled = enabled });

    private bool HasKeys => _registry.KeyExists(RegistryHive.CurrentUser, RegistryView.Registry64, Command);

    [Fact]
    public async Task Start_WritesWhenOn_AndASaveThatTurnsItOffRemoves()
    {
        using var sync = Sync(SessionAccountMatch.Same, enabled: true);
        Assert.False(HasKeys); // nothing before StartAsync (S-17)

        await sync.StartAsync();
        Assert.True(HasKeys);

        Set(false);
        _settings.Changed += Raise.EventWith(new SettingsChangedEventArgs(_settings.Current, _settings.Current));
        _ui.RunAll();

        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (HasKeys && watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        Assert.False(HasKeys);
    }

    [Fact]
    public async Task ALanguageChange_RewritesTheText()
    {
        using var sync = Sync(SessionAccountMatch.Same, enabled: true);
        await sync.StartAsync();
        Assert.Equal("Удалить с помощью Uninstaller", MenuText);

        _localizer.Apply(AppLanguage.En);
        _settings.Changed += Raise.EventWith(new SettingsChangedEventArgs(_settings.Current, _settings.Current));
        _ui.RunAll();

        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (MenuText != "Uninstall with Uninstaller" && watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        Assert.Equal("Uninstall with Uninstaller", MenuText);
    }

    private string? MenuText => (_registry.GetValue(RegistryHive.CurrentUser, RegistryView.Registry64, Command[..^@"\command".Length], "MUIVerb")
        as RegistryStringValue)?.Value;

    [Theory]
    [InlineData(SessionAccountMatch.Different)]
    [InlineData(SessionAccountMatch.Unknown)]
    public async Task AnotherOrUnknownAccount_NothingIsWritten(SessionAccountMatch account)
    {
        using var sync = Sync(account, enabled: true);

        await sync.StartAsync();

        Assert.Equal(0, _registry.CallCount(FakeRegistryOperation.SetValue));
        Assert.False(HasKeys);
    }

    [Fact]
    public async Task Off_LeftoverKeysAreRemoved_EvenForAnUnknownAccount()
    {
        _registry.AddKey(RegistryHive.CurrentUser, RegistryView.Registry64, Command);
        using var sync = Sync(SessionAccountMatch.Unknown, enabled: false);

        await sync.StartAsync();

        Assert.False(HasKeys);
    }
}
