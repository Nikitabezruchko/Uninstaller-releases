using Uninstaller.App.Screens.Uninstall;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.App.Tests.Screens.Uninstall;

/// <summary>F-057 behind the one "Uninstall" button, on the real workflow over the fakes (S-17): nothing is started or removed on this machine.</summary>
public sealed class ForcedUninstallFlowTests : IDisposable
{
    private readonly UninstallRig _rig = new();

    public void Dispose() => _rig.Dispose();

    /// <summary>Discord whose uninstaller file is gone; the entry and the data are still there.</summary>
    private Task<(UninstallConfirmViewModel Dialog, Task Command)> PressWithoutUninstallerAsync()
    {
        _rig.DiscordAndSteam();
        _rig.Files.DeleteFile(UninstallRig.Discord + @"\Update.exe");
        return _rig.PressRemoveAsync("Discord");
    }

    [Fact]
    public async Task AC2_Cancel_ChangesNothing()
    {
        var (dialog, command) = await PressWithoutUninstallerAsync();

        dialog.CancelCommand.Execute(null);
        await command;

        Assert.Null(_rig.Coordinator.Flow);
        Assert.Equal(0, _rig.Scanner.Calls);
        Assert.Empty(_rig.Runner.Calls);
        Assert.Empty(_rig.Journal.Entries);
    }

    [Fact]
    public async Task AC1_MissingUninstaller_SearchesAndOffersTheChoice_NothingIsRemovedWithoutIt()
    {
        var (dialog, command) = await PressWithoutUninstallerAsync();
        var questions = 0;
        _rig.Host.PropertyChanged += (_, _) => questions += _rig.Host.Current is UninstallerQuestionViewModel ? 1 : 0;
        Assert.True(dialog.WithoutUninstaller);

        UninstallRig.Click(dialog, 1);
        await command;
        var flow = _rig.Flow;
        await _rig.UntilAsync(() => flow.IsSelection);

        Assert.Equal(StepState.Skipped, flow.Steps.Single(s => s.Id == "uninstaller").State);
        Assert.Empty(_rig.Runner.Calls);
        Assert.Equal(0, questions);
        Assert.Equal(1, _rig.Scanner.Calls);
        Assert.Equal("forced", _rig.Journal.Entries[0].Data["mode"]);

        flow.Results!.DeclineCommand.Execute(null);
        await _rig.UntilAsync(() => flow.IsSummary);

        Assert.Contains("не запускался", flow.Summary!.Title, StringComparison.Ordinal);
        Assert.Equal("Деинсталлятор не запускался", flow.Summary.NativeText);
        Assert.True(_rig.Files.Exists(UninstallRig.DiscordData)); // declined: nothing was removed
        Assert.DoesNotContain(_rig.Journal.Entries, e => e.Kind == JournalActionKind.UninstallerStarted);
        Assert.Equal("forced", _rig.Journal.Entries[^1].Data["mode"]);
    }

    /// <summary>This replaced "only remove the entry" (F-056): every Uninstall key of the program is offered, ticked, and goes to the quarantine.</summary>
    [Theory]
    [InlineData("user")]
    [InlineData("machine32")]
    [InlineData("msi")]
    public async Task GhostEntry_IsOfferedAndRemovedWithTheFindings(string kind)
    {
        const string code = "{11111111-2222-3333-4444-555555555555}";
        const string gone = "\"C:\\Program Files\\Ghost\\unins000.exe\"";
        var keys = new List<(RegistryHive Hive, RegistryView View, string Path)>();
        switch (kind)
        {
            case "user":
                UninstallKeyBuilder.User(_rig.Registry, "Ghost").Program("Ghost", gone);
                keys.Add((RegistryHive.CurrentUser, RegistryView.Registry64, $@"{UninstallKeyBuilder.UserRoot}\Ghost"));
                break;
            case "machine32":
                UninstallKeyBuilder.Machine32(_rig.Registry, "Ghost").Program("Ghost", gone);
                keys.Add((RegistryHive.LocalMachine, RegistryView.Registry32, $@"{UninstallKeyBuilder.MachineRoot}\Ghost"));
                break;
            default:
                _rig.Files.AddFile(@"C:\Windows\System32\msiexec.exe", "x");
                UninstallKeyBuilder.Machine64(_rig.Registry, code).Program("Ghost", "MsiExec.exe /I" + code).Number("WindowsInstaller", 1);
                UninstallKeyBuilder.Machine32(_rig.Registry, "Wrapper").Program("Ghost setup", "msiexec.exe /x " + code);
                keys.Add((RegistryHive.LocalMachine, RegistryView.Registry64, $@"{UninstallKeyBuilder.MachineRoot}\{code}"));
                keys.Add((RegistryHive.LocalMachine, RegistryView.Registry32, $@"{UninstallKeyBuilder.MachineRoot}\Wrapper"));
                break;
        }

        Assert.All(keys, k => Assert.True(_rig.Registry.KeyExists(k.Hive, k.View, k.Path)));
        var flow = await _rig.StartFlowAsync("Ghost");
        await _rig.UntilAsync(() => flow.IsSelection);

        flow.Results!.RemoveCommand.Execute(null);
        await _rig.UntilAsync(() => flow.IsSummary);

        Assert.All(keys, k => Assert.False(_rig.Registry.KeyExists(k.Hive, k.View, k.Path)));
        Assert.Empty(_rig.Runner.Calls);
        Assert.Contains(_rig.Files.EnumerateRecursive(@"C:\$UninstallerQuarantine"), e => !e.IsDirectory); // a copy to restore from
    }

    [Fact]
    public async Task WorkingUninstaller_IsStarted_NotSkipped()
    {
        _rig.DiscordAndSteam();
        var flow = await _rig.StartFlowAsync("Discord");
        await _rig.UntilAsync(() => flow.IsSelection);

        Assert.Single(_rig.Runner.Calls);
        Assert.NotEqual("forced", _rig.Journal.Entries[0].Data.GetValueOrDefault("mode"));
    }

    [Fact]
    public async Task UninstallerThatDoesNotStart_TheNextPressGoesWithoutIt()
    {
        _rig.DiscordAndSteam();
        _rig.Runner.FailStart = true;
        _rig.Runner.StartError = 1450; // not a refusal (FR-5): the next press goes without the uninstaller
        var first = await _rig.StartFlowAsync("Discord");
        await _rig.UntilAsync(() => first.IsSummary);
        Assert.True(first.Summary!.CanRetryWithoutUninstaller);
        Assert.Contains("ещё раз", first.Summary.FailureText, StringComparison.Ordinal);
        Assert.Equal(0, _rig.Scanner.Calls);
        first.DoneCommand.Execute(null);
        await _rig.UntilAsync(() => _rig.Coordinator.Flow is null);
        var started = _rig.Runner.Calls.Count;

        var (dialog, command) = await _rig.PressRemoveAsync("Discord");
        Assert.True(dialog.WithoutUninstaller);
        UninstallRig.Click(dialog, 1);
        await command;
        var second = _rig.Flow;
        await _rig.UntilAsync(() => second.IsSelection);

        Assert.Equal(started, _rig.Runner.Calls.Count);
    }

    [Fact]
    public async Task AfterAFailedStart_AnUpdatedProgramIsCheckedAnew()
    {
        _rig.DiscordAndSteam();
        _rig.Runner.FailStart = true;
        _rig.Runner.StartError = 1450; // not a refusal (FR-5): the next press goes without the uninstaller
        var first = await _rig.StartFlowAsync("Discord");
        await _rig.UntilAsync(() => first.IsSummary);
        first.DoneCommand.Execute(null);
        await _rig.UntilAsync(() => _rig.Coordinator.Flow is null);
        UninstallKeyBuilder.User(_rig.Registry, "Discord").Text("DisplayVersion", "2.0");

        var (dialog, command) = await _rig.PressRemoveAsync("Discord");

        Assert.False(dialog.WithoutUninstaller);
        Assert.True(dialog.Content.HasCommand);
        dialog.CancelCommand.Execute(null);
        await command;
    }

    [Fact]
    public async Task AC3_TheProgramVanishedBetweenTheSelectionAndThePress_NothingStarts()
    {
        _rig.DiscordAndSteam();
        await _rig.Catalog.LoadAsync(UninstallRig.Ct);
        _rig.Selection.Set(_rig.Catalog.Current.Programs.Single(p => p.DisplayName == "Discord"));
        await _rig.Inspector.WhenIdleAsync();
        _rig.Ui.RunAll();
        _rig.Files.DeleteFile(UninstallRig.Discord + @"\Update.exe");
        _rig.Registry.DeleteKeyTree(Core.Abstractions.RegistryHive.CurrentUser, Core.Abstractions.RegistryView.Registry64,
            $@"{UninstallKeyBuilder.UserRoot}\Discord");
        await _rig.Catalog.LoadAsync(UninstallRig.Ct);

        var command = _rig.Inspector.RemoveCommand.ExecuteAsync(null);
        var dialog = await _rig.DialogAsync<UninstallConfirmViewModel>();
        await _rig.UntilAsync(() => !dialog.Content.IsChecking);

        Assert.Contains(dialog.Content.Warnings, w => w.Text.Contains("Ничего не изменено", StringComparison.Ordinal));
        Assert.False(dialog.Buttons[1].Command.CanExecute(null));
        dialog.CancelCommand.Execute(null);
        await command;
        Assert.Null(_rig.Coordinator.Flow);
        Assert.Equal(0, _rig.Scanner.Calls);
        Assert.Empty(_rig.Journal.Entries);
    }
}
