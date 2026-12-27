using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Screens.Uninstall;
using Uninstaller.App.Shell;
using Uninstaller.App.Tests.Screens.Uninstall;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Uninstall;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Shell;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.App.Tests.Shell;

/// <summary>F-078 AC-3..AC-7: the request over the real coordinator, workflow and resolver on fakes (S-17).</summary>
public sealed class ExternalUninstallHandlerTests : IDisposable
{
    private const string Exe = UninstallRig.Discord + @"\app-1.0\Discord.exe";

    private readonly UninstallRig _rig = new UninstallRig().DiscordAndSteam();
    private readonly List<InstalledProgram> _revealed = [];
    private readonly ListLogger<ExternalUninstallHandler> _log = new();
    private bool _busy;
    private bool _settingsOpen;
    private Action _afterResolve = () => { };

    private ExternalUninstallHandler Handler()
    {
        var normalizer = new PathNormalizer(_rig.System.Environment, _rig.Files);
        var settings = Substitute.For<ISettingsStore>();
        settings.Current.Returns(new AppSettings { QuarantineFolder = @"C:\$UninstallerQuarantine" });
        var anchors = new AnchorService(normalizer, _rig.System.Environment, _rig.Files, _rig.Registry, new FakePackageManager(), settings, [],
            new ListLogger<AnchorService>());
        var resolver = new ProgramByFileResolver(new ProgramCatalogRefresh(_rig.Catalog, new ListLogger<ProgramCatalogRefresh>()), anchors, normalizer, _rig.System.Environment, _rig.Files,
            NullLogger<ProgramByFileResolver>.Instance);
        return new ExternalUninstallHandler(
            async (path, ct) =>
            {
                var owner = await resolver.ResolveAsync(path, ct);
                _afterResolve();
                return owner;
            },
            _rig.Files, _rig.System.Environment, _rig.DialogsService, () => _settingsOpen,
            new RemovalActivity(() => _busy || _rig.Coordinator.IsBusy, () => _rig.BatchCoordinator.IsBusy),
            () => Task.CompletedTask, () => { }, _revealed.Add, _rig.Coordinator.ExecuteAsync, _rig.L, _log);
    }

    public void Dispose() => _rig.Dispose();

    [Fact]
    public async Task AC4_AC7_ExeOfAProgram_OpensItsConfirmation_AndNothingIsRemovedBeforeRemove()
    {
        var request = Handler().HandleAsync(Exe);

        var dialog = await _rig.DialogAsync<UninstallConfirmViewModel>();

        Assert.Equal(["Discord"], _revealed.Select(p => p.DisplayName));
        Assert.True(_rig.System.Mutations.IsEmpty);
        UninstallRig.Click(dialog, 0); // "Cancel"
        await _rig.UntilAsync(() => request.IsCompleted);
        Assert.Null(_rig.Coordinator.Flow);
        Assert.True(_rig.System.Mutations.IsEmpty);
        Assert.Empty(_rig.Runner.Calls);
    }

    [Theory]
    [InlineData(@"C:\Gone\a.exe")]
    [InlineData(UninstallRig.DiscordData + @"\settings.json")]
    [InlineData("%VAR%")]
    public async Task AC3_NotAnExistingExeOrLnk_IsIgnored(string path)
    {
        await Handler().HandleAsync(path);
        _rig.Ui.RunAll();

        Assert.Null(_rig.Host.Current);
        Assert.Empty(_revealed);
    }

    [Fact]
    public async Task AC5_NoOwner_InformationDialog_NothingSelected()
    {
        _rig.Files.AddFile(@"C:\Loose\a.exe", "x");

        var request = Handler().HandleAsync(@"C:\Loose\a.exe");
        var dialog = await _rig.DialogAsync<MessageDialogViewModel>();

        Assert.Empty(_revealed);
        UninstallRig.Click(dialog, 0);
        await _rig.UntilAsync(() => request.IsCompleted);
        Assert.Null(_rig.Coordinator.Flow);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the scenario starts while the owner is being looked up
    public async Task AC6_ActiveRemoval_IsRefused(bool startsDuringResolve)
    {
        _busy = !startsDuringResolve;
        _afterResolve = () => _busy = true;

        var request = Handler().HandleAsync(Exe);
        var dialog = await _rig.DialogAsync<MessageDialogViewModel>();

        Assert.Empty(_revealed);
        UninstallRig.Click(dialog, 0);
        await _rig.UntilAsync(() => request.IsCompleted);
        Assert.Null(_rig.Coordinator.Flow);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void AC6_EachScenario_MakesItBusy(bool uninstall, bool batch) =>
        Assert.True(new RemovalActivity(() => uninstall, () => batch).IsBusy);

    [Fact]
    public async Task ARunningBatch_BlocksTheSingleRemoval_AndTheSignalComesThroughTheUiQueue()
    {
        await _rig.Catalog.LoadAsync(UninstallRig.Ct);
        var program = _rig.Catalog.Current.Programs.Single(p => p.DisplayName == "Discord");
        var signals = 0;
        _rig.Coordinator.CanExecuteChanged += (_, _) => signals++;

        var run = _rig.Batch.Create([program], Substitute.For<IBatchHost>())!;
        Assert.False(_rig.Coordinator.CanExecute(program));
        _rig.Ui.RunAll();
        Assert.Equal(1, signals);

        run.Abandon();
        _rig.Ui.RunAll();
        Assert.True(_rig.Coordinator.CanExecute(program));
        Assert.Equal(2, signals);
    }

    [Fact]
    public async Task ANetworkDrive_IsIgnored()
    {
        _rig.System.Environment.AddVolume(@"Z:\", VolumeKind.Network);
        _rig.Files.AddFile(@"Z:\a.exe", "x");

        await Handler().HandleAsync(@"Z:\a.exe");
        _rig.Ui.RunAll();

        Assert.Null(_rig.Host.Current);
        Assert.Empty(_revealed);
    }

    [Fact]
    public async Task OpenSettings_DropsTheRequest()
    {
        _settingsOpen = true;

        await Handler().HandleAsync(Exe);
        _rig.Ui.RunAll();

        Assert.Null(_rig.Host.Current);
        Assert.Empty(_revealed);
    }
}
