using NSubstitute;
using Uninstaller.App.Screens.Uninstall;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.App.Tests.Screens.Uninstall;

/// <summary>F-057 "the uninstaller refused" on the screens, over the real workflow and fakes (S-17).</summary>
public sealed class RefusedUninstallFlowTests : IDisposable
{
    private const string Warning = "Uninstaller сам удалит папку программы";

    private readonly UninstallRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private void Crashing()
    {
        _rig.DiscordAndSteam(removesEntry: false);
        _rig.Runner.OnRun = (_, _) => unchecked((int)0xC0000005);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dialog_WarnsOfTheAutomaticRemoval_AndSaysWhenItCannotBeUndone(bool quarantine)
    {
        _rig.DiscordAndSteam();
        _rig.Settings = _rig.Settings with { UseFileQuarantine = quarantine };

        var (dialog, command) = await _rig.PressRemoveAsync("Discord");

        var warning = Assert.Single(dialog.Content.Warnings, w => w.Text.Contains(Warning, StringComparison.Ordinal));
        Assert.False(warning.IsError);
        Assert.Equal(!quarantine, warning.Text.Contains("вернуть её будет нельзя", StringComparison.Ordinal));
        dialog.CancelCommand.Execute(null);
        await command;
    }

    [Fact]
    public async Task Dialog_DoesNotWarn_ForASystemComponent()
    {
        _rig.DiscordAndSteam();
        UninstallKeyBuilder.User(_rig.Registry, "Discord").Number("SystemComponent", 1);
        await _rig.Catalog.LoadAsync(UninstallRig.Ct);
        var program = _rig.Catalog.Current.Programs.Single(p => p.DisplayName == "Discord");
        var dialog = new UninstallConfirmViewModel(program, _rig.Method, [], _rig.Ui, _rig.L, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        await dialog.CheckAsync();
        _rig.Ui.RunAll();

        Assert.DoesNotContain(dialog.Content.Warnings, w => w.Text.Contains(Warning, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("registry", ProgramTraits.None, InstallerType.Unknown, true)]
    [InlineData("registry", ProgramTraits.System, InstallerType.Unknown, false)]
    [InlineData("registry", ProgramTraits.NoLeftoverSearch, InstallerType.Unknown, false)]
    [InlineData("store", ProgramTraits.None, InstallerType.Store, false)]
    public async Task Dialog_WarnsOnlyWhereTheRuleActs(string source, ProgramTraits traits, InstallerType type, bool warns)
    {
        var id = new ProgramId("x");
        var program = new InstalledProgram(id, "Zephyr", source,
            new ProgramData { DisplayName = "Zephyr", KeyName = "Zephyr", InstallerType = type, UninstallString = new(@"C:\Zephyr\unins000.exe", false) },
            [@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Zephyr"],
            traits, InstallPathState.Present);
        var check = Substitute.For<IUninstallerCheck>();
        check.CheckAsync(program, Arg.Any<CancellationToken>()).Returns(new UninstallerCheck(@"C:\Zephyr\unins000.exe", null));
        var dialog = new UninstallConfirmViewModel(program, check, [], _rig.Ui, _rig.L, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        await dialog.CheckAsync();
        _rig.Ui.RunAll();

        Assert.Equal(warns, dialog.Content.Warnings.Any(w => w.Text.Contains(Warning, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task StopWhileTheFolderGoes_EndsWithTheSummary_WithoutTheList()
    {
        Crashing();
        _rig.ItemGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var flow = await _rig.StartFlowAsync("Discord");
        await _rig.UntilAsync(() => _rig.ItemsStarted > 0 && flow.StopRemovalCommand.CanExecute(null));

        flow.StopRemovalCommand.Execute(null);
        _rig.ItemGate.SetResult();
        await _rig.UntilAsync(() => flow.IsSummary || flow.IsSelection);

        Assert.True(flow.IsSummary);
        Assert.Contains("отказал", flow.Summary!.RefusalText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARefusal_RemovesTheFolderByItself_AndTheSummarySaysWhatHappened()
    {
        Crashing();

        var flow = await _rig.StartFlowAsync("Discord");
        await _rig.UntilAsync(() => flow.IsSelection);

        Assert.False(_rig.Files.Exists(UninstallRig.Discord + @"\Update.exe"));
        Assert.Equal("Удаление остатков…", flow.RemovalHint); // the list starts from a clean screen
        Assert.False(flow.StopRemovalCommand.CanExecute(null));
        flow.Results!.DeclineCommand.Execute(null);
        await _rig.UntilAsync(() => flow.IsSummary);

        var summary = flow.Summary!;
        Assert.Equal("Файлы Discord удалены, запись в списке осталась", summary.Title);
        Assert.False(summary.ProgramRemoved);
        Assert.Contains("Деинсталлятор отказал (код -1073741819)", summary.RefusalText, StringComparison.Ordinal);
        Assert.True(summary.QuarantinedCount > 0); // the automatic removal is in the numbers
        Assert.Null(summary.NoRemovalText);
        Assert.False(summary.CanRetryWithoutUninstaller);
    }

    [Fact]
    public async Task ARefusal_WithTheOfferedListRemoved_SaysRemoved()
    {
        Crashing();
        var flow = await _rig.StartFlowAsync("Discord");
        await _rig.UntilAsync(() => flow.IsSelection);

        flow.Results!.RemoveCommand.Execute(null);
        await _rig.UntilAsync(() => flow.IsSummary);

        Assert.Equal("Discord удалена", flow.Summary!.Title);
        Assert.True(flow.Summary.ProgramRemoved);
        Assert.False(_rig.Registry.KeyExists(RegistryHive.CurrentUser, RegistryView.Registry64, $@"{UninstallKeyBuilder.UserRoot}\Discord"));
    }

    [Fact]
    public async Task WhileTheFolderGoes_TheScreenSaysTheUninstallerRefused()
    {
        Crashing();
        _rig.ItemGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var flow = await _rig.StartFlowAsync("Discord");
        await _rig.UntilAsync(() => _rig.ItemsStarted > 0 && flow.IsRemoval && flow.RemovalHint.Contains("отказал", StringComparison.Ordinal));

        Assert.Equal("Деинсталлятор отказал (код -1073741819) — Uninstaller удаляет программу сам", flow.RemovalHint);
        Assert.True(flow.StopRemovalCommand.CanExecute(null));
        _rig.ItemGate.SetResult();
        await _rig.UntilAsync(() => flow.IsSelection);
    }
}
