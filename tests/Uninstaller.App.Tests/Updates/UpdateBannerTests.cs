using Microsoft.Extensions.Logging.Abstractions;
using Uninstaller.App.SettingsWindow;
using Uninstaller.App.Tests.Screens.Programs;
using Uninstaller.App.Tests.SettingsWindow;
using Uninstaller.App.Tests.Ui;
using Uninstaller.App.Updates;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Updates;
using Uninstaller.Testing.Fakes;
using Uninstaller.Testing.Scenarios;

namespace Uninstaller.App.Tests.Updates;

/// <summary>F-081 FR-4, FR-6 in the App: banner, the single press, gate, settings (S-17: fakes only).</summary>
public sealed class UpdateBannerTests : IDisposable
{
    private readonly UpdateWorld _world = new();
    private readonly ScriptedDialogs _dialogs = new();
    private int _closed;

    public void Dispose() => _world.Dispose();

    private UpdateBannerViewModel Banner() => new(
        _world.Config, _world.Checker(), _world.Downloader(), _world.Installer(), _world.Gate, _world.Settings, _dialogs,
        ProgramTestData.Localizer(AppLanguage.En), new ImmediateDispatcher(), _world.Time, () => _closed++,
        NullLogger<UpdateBannerViewModel>.Instance);

    private UpdateStartup Startup(UpdateBannerViewModel banner) => new(_world.Config, _world.Folders, banner, NullLogger<UpdateStartup>.Instance);

    [Fact]
    public async Task BannerShown_NothingPressed_OneRequest_NoFiles_AC4()
    {
        _world.Publish();
        using var banner = Banner();

        await Startup(banner).RunAsync();

        Assert.True(banner.IsVisible);
        Assert.Equal("Version 2.0.0 is available", banner.Title);
        Assert.Equal("en notes", banner.Notes);
        Assert.Single(_world.Transport.Requests);
        Assert.False(_world.Fs.Exists(UpdateWorld.Folder));
    }

    [Fact]
    public async Task InactiveFeature_Startup_DoesNothing()
    {
        _world.Config = UpdateConfig.Create(null, null, "1.0.0");
        using var banner = Banner();

        await Startup(banner).RunAsync();

        Assert.False(banner.IsVisible);
        Assert.Empty(_world.Transport.Requests);
        Assert.False(_world.Fs.Exists(UpdateWorld.Folder));
        Assert.Null(_world.Settings.Current.LastUpdateCheckUtc);
    }

    [Fact]
    public async Task LaterHides_ManualCheckShowsAgain_SkipIsRemembered_AC3()
    {
        _world.Publish();
        using var banner = Banner();
        await banner.CheckAsync(manual: false);

        banner.LaterCommand.Execute(null);
        Assert.False(banner.IsVisible);

        await banner.CheckAsync(manual: true);
        Assert.True(banner.IsVisible);

        await banner.SkipCommand.ExecuteAsync(null);
        Assert.False(banner.IsVisible);
        Assert.Equal("2.0.0", _world.Settings.Current.SkippedUpdateVersion);
    }

    [Fact]
    public async Task OnePress_DownloadsInstallsAndCloses_AC6()
    {
        _world.Publish();
        using var banner = Banner();
        await banner.CheckAsync(manual: true);
        Assert.Empty(_world.Runner.Calls);
        _dialogs.Handler = Show;

        await banner.DownloadCommand.ExecuteAsync(null);

        var dialog = Assert.IsType<InstallUpdateViewModel>(Assert.Single(_dialogs.Shown));
        Assert.Empty(dialog.Buttons);
        Assert.False(dialog.CancelCommand.CanExecute(null));
        Assert.Single(_world.Runner.Calls);
        Assert.Equal(1, _closed);
    }

    [Fact]
    public async Task DialogCancelledBeforeItIsShown_NothingStarted()
    {
        _world.Publish();
        using var banner = Banner();
        await banner.CheckAsync(manual: true);

        await banner.DownloadCommand.ExecuteAsync(null); // the default handler cancels

        Assert.True(banner.IsReady);
        Assert.Empty(_world.Runner.Calls);
        Assert.Equal(0, _closed);
    }

    [Fact]
    public async Task SettingsWindow_UpdateButton_ClosesTheWindow_AndInstalls()
    {
        _world.Publish();
        using var banner = Banner();
        await banner.CheckAsync(manual: false);
        banner.LaterCommand.Execute(null);
        var form = new SettingsFormViewModel(
            _world.Settings, ProgramTestData.Localizer(AppLanguage.En), new FakeOperations(), new FakePicker(),
            new FakeSystemEnvironment(), Saver(), new SettingsRig().Checker, updates: banner);
        var window = new SettingsDialogViewModel(form, ProgramTestData.Localizer(AppLanguage.En));
        Assert.True(form.IsUpdateOffered); // found before the window was opened

        form.CheckUpdatesAutomatically = false;
        Assert.True(form.UpdateNowCommand.CanExecute(null)); // a change is already saved

        _dialogs.Handler = dialog =>
        {
            Assert.True(window.Result.IsCompleted); // the window is gone before the installation covers the shell
            Assert.True(banner.IsVisible);
            return Show(dialog);
        };
        await form.UpdateNowCommand.ExecuteAsync(null);

        Assert.Null(await window.Result);
        Assert.Single(_world.Runner.Calls);
        Assert.Equal(1, _closed);
    }

    [Fact]
    public void SettingsWindow_NoUpdate_NoButton()
    {
        using var banner = Banner();
        var form = new SettingsFormViewModel(
            _world.Settings, ProgramTestData.Localizer(AppLanguage.En), new FakeOperations(), new FakePicker(),
            new FakeSystemEnvironment(), Saver(), new SettingsRig().Checker, updates: banner);

        Assert.False(form.IsUpdateOffered);
        Assert.False(form.UpdateNowCommand.CanExecute(null));
    }

    private SettingsSaver Saver() => new(_world.Settings, new FakeOperations(), ProgramTestData.Localizer(AppLanguage.En));

    private static Task Show(Uninstaller.App.Dialogs.DialogViewModel dialog)
    {
        dialog.OnShown();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ForeignFileInTheUpdatesFolder_NamesTheFolder_NothingStarted()
    {
        _world.Publish();
        var banner = Banner();
        await banner.CheckAsync(manual: true);
        await banner.DownloadCommand.ExecuteAsync(null);
        _world.Fs.AddFile(UpdateWorld.Folder + @"\setup.log", "left behind");
        _dialogs.Handler = Show;

        await banner.InstallCommand.ExecuteAsync(null);

        Assert.Contains(UpdateWorld.Folder, banner.Message, StringComparison.Ordinal);
        Assert.True(banner.IsReady);
        Assert.Empty(_world.Runner.Calls);
        Assert.Equal(0, _closed);
    }

    [Fact]
    public async Task Blocked_ButtonDisabled_AndARemovalStartedUnderTheDialogStillStopsIt_AC6()
    {
        _world.Publish();
        using var banner = Banner();
        await banner.CheckAsync(manual: true);
        _world.Gate.Blocked = true;
        await banner.DownloadCommand.ExecuteAsync(null);

        Assert.Empty(_dialogs.Shown);
        Assert.False(banner.InstallCommand.CanExecute(null));
        Assert.NotNull(banner.Message);

        _world.Gate.Blocked = false;
        await banner.RefreshGateAsync();
        Assert.True(banner.InstallCommand.CanExecute(null));
        _dialogs.Handler = dialog =>
        {
            _world.Gate.Blocked = true;
            return Show(dialog);
        };

        await banner.InstallCommand.ExecuteAsync(null);

        Assert.Empty(_world.Runner.Calls);
        Assert.Equal(0, _closed);
        Assert.False(banner.InstallCommand.CanExecute(null));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(null)]
    public async Task Gate_EverySourceBlocksByItself_AC6(int? source)
    {
        var gate = new UpdateInstallGate(
            () => source == 0, () => source == 1, () => source == 2, new ImmediateDispatcher());

        Assert.Equal(source is not null, await gate.IsBlockedAsync());
    }

    [Fact]
    public async Task Gate_SourceThatThrows_Blocks()
    {
        var gate = new UpdateInstallGate(
            () => throw new InvalidOperationException(), () => false, () => false, new ImmediateDispatcher());

        Assert.True(await gate.IsBlockedAsync());
    }

    [Fact]
    public async Task SettingsForm_ManualCheck_ShowsResult_AndKeepsTheSwitch_AC1_AC7()
    {
        using var banner = Banner();
        var form = new SettingsFormViewModel(
            _world.Settings, ProgramTestData.Localizer(AppLanguage.En), new FakeOperations(), new FakePicker(),
            new FakeSystemEnvironment(), Saver(), new SettingsRig().Checker, updates: banner);

        await form.CheckUpdatesCommand.ExecuteAsync(null);
        Assert.Equal("Could not check for updates", form.UpdateCheckResult);

        _world.Publish();
        await form.CheckUpdatesCommand.ExecuteAsync(null);
        Assert.Equal("Version 2.0.0 is available", form.UpdateCheckResult);

        form.CheckUpdatesAutomatically = false;
        await form.Pending;
        Assert.False(_world.Settings.Current.CheckUpdatesAutomatically);
        Assert.NotNull(_world.Settings.Current.LastUpdateCheckUtc);
    }

    [Fact]
    public void DefaultBuild_HasNoAddressAndNoKey_Inactive()
    {
        Assert.False(CompositionRoot.CreateUpdateConfig(typeof(CompositionRoot).Assembly).IsActive);
    }
}
