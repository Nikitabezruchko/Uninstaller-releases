using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Screens.Batch;
using Uninstaller.App.Shell;
using Uninstaller.App.Tests.Screens.Uninstall;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Shell;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.App.Tests.Qa;

/// <summary>Milestone 7: batch uninstall (F-076) against the Explorer menu request (F-078 FR-6), real coordinators on fakes (S-17).</summary>
public sealed class QaM7BatchExplorerTests : IDisposable
{
    private const string Exe = UninstallRig.Discord + @"\app-1.0\Discord.exe";

    private readonly UninstallRig _rig = new UninstallRig().DiscordAndSteam();
    private readonly List<InstalledProgram> _revealed = [];
    private readonly ListLogger<ExternalUninstallHandler> _log = new();

    public void Dispose() => _rig.Dispose();

    private ExternalUninstallHandler Handler()
    {
        var normalizer = new PathNormalizer(_rig.System.Environment, _rig.Files);
        var settings = Substitute.For<ISettingsStore>();
        settings.Current.Returns(new AppSettings { QuarantineFolder = @"C:\$UninstallerQuarantine" });
        var anchors = new AnchorService(normalizer, _rig.System.Environment, _rig.Files, _rig.Registry, new FakePackageManager(), settings, [],
            new ListLogger<AnchorService>());
        var resolver = new ProgramByFileResolver(new ProgramCatalogRefresh(_rig.Catalog, new ListLogger<ProgramCatalogRefresh>()), anchors, normalizer,
            _rig.System.Environment, _rig.Files, NullLogger<ProgramByFileResolver>.Instance);
        return new ExternalUninstallHandler(resolver.ResolveAsync, _rig.Files, _rig.System.Environment, _rig.DialogsService, () => false,
            new RemovalActivity(() => _rig.Coordinator.IsBusy, () => _rig.BatchCoordinator.IsBusy),
            () => Task.CompletedTask, () => { }, _revealed.Add, _rig.Coordinator.ExecuteAsync, _rig.L, _log);
    }

    private async Task CheckTheGameAsync()
    {
        await _rig.Catalog.LoadAsync(UninstallRig.Ct);
        _rig.Checks.SetMode(true);
        Assert.Null(_rig.Checks.SetChecked(_rig.Catalog.Current.Programs.Single(p => p.DisplayName == "Some Game"), true));
        _rig.Checks.ListOrder = () => [.. _rig.Catalog.Current.Programs];
        _rig.Runner.OnRun = (_, _) =>
        {
            _rig.Registry.DeleteKeyTree(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{UninstallKeyBuilder.MachineRoot}\Steam App 100");
            _rig.DeleteTree(UninstallRig.Game);
            return 0;
        };
    }

    [Fact]
    public async Task RequestWhileTheBatchConfirmationIsOpen_IsDropped_TheDialogStays()
    {
        await CheckTheGameAsync();
        var start = _rig.BatchCoordinator.StartAsync();
        var dialog = await _rig.DialogAsync<BatchConfirmViewModel>();

        await Handler().HandleAsync(Exe);
        _rig.Ui.RunAll();

        Assert.Same(dialog, _rig.Host.Current);
        Assert.Empty(_revealed);
        UninstallRig.Click(dialog, 0);
        await start;
        Assert.Null(_rig.BatchCoordinator.Flow);
        Assert.Empty(_rig.Runner.Calls);
    }

    [Fact]
    public async Task RequestDuringARunningBatchAndOnItsSummary_IsAnsweredBusy_AndTheBatchIsNotTouched()
    {
        await CheckTheGameAsync();
        _rig.Scanner.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = _rig.BatchCoordinator.StartAsync();
        var confirm = await _rig.DialogAsync<BatchConfirmViewModel>();
        await _rig.UntilAsync(() => !confirm.Content.IsChecking);
        UninstallRig.Click(confirm, 1);
        await start;
        var flow = _rig.BatchCoordinator.Flow!;
        await _rig.UntilAsync(() => _rig.Scanner.Calls == 1);

        await RefusedAsBusyAsync();
        Assert.Same(flow, _rig.BatchCoordinator.Flow);

        _rig.Scanner.Gate.SetResult();
        await _rig.UntilAsync(() =>
        {
            if (flow.Current is { IsSelection: true, Results: { } results } && results.DeclineCommand.CanExecute(null))
            {
                results.DeclineCommand.Execute(null);
            }

            return flow.IsSummary;
        });

        await RefusedAsBusyAsync(); // the summary of the batch is still its scenario
        Assert.Single(_rig.Runner.Calls); // only the queued program was ever started
    }

    private async Task RefusedAsBusyAsync()
    {
        var request = Handler().HandleAsync(Exe);
        var dialog = await _rig.DialogAsync<MessageDialogViewModel>();
        Assert.Empty(_revealed);
        UninstallRig.Click(dialog, 0);
        await _rig.UntilAsync(() => request.IsCompleted);
        await _rig.UntilAsync(() => _rig.Host.Current is null);
        Assert.Null(_rig.Coordinator.Flow);
    }
}
