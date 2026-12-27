using Uninstaller.App.Dialogs;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.LostPrograms;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.App.Tests.Screens.Uninstall;

/// <summary>F-093: cleaning up a folder Windows has no entry of, from the question to the summary, over the fakes (S-17).</summary>
public sealed class LostProgramFlowTests : IDisposable
{
    private const string Orphan = @"C:\Program Files\Orphan";

    private readonly UninstallRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private async Task<LostProgram> FindAsync()
    {
        _rig.DiscordAndSteam();
        _rig.Registry.AddControlSet().AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList"); // the services and the users of Windows
        _rig.Files.AddFile(Orphan + @"\app.exe", "x");
        _rig.Files.AddFile(Orphan + @"\unins000.exe", "x");
        return Assert.Single((await _rig.LostPrograms.FindAsync(UninstallRig.Ct)).Programs);
    }

    private string? Toast => _rig.Shell.Notices.Toast;

    [Fact]
    public async Task Confirmed_NothingIsMarked_WhatTheUserMarksGoesToTheQuarantine()
    {
        var lost = await FindAsync();

        var command = _rig.Coordinator.ExecuteLostAsync(lost);
        var question = await _rig.DialogAsync<ConfirmDialogViewModel>();
        Assert.Contains(Orphan, question.Message, StringComparison.Ordinal);
        UninstallRig.Click(question, 0);
        await command;
        var flow = _rig.Flow;
        await _rig.UntilAsync(() => flow.IsSelection);
        Assert.DoesNotContain(flow.Results!.Rows, r => r.IsChecked);
        Assert.Empty(_rig.Runner.Calls); // its uninstaller is never started

        flow.Results.ToggleCommand.Execute(flow.Results.Rows.First(r => r.CanToggle && r.Finding.Target is FileSystemTarget { IsDirectory: true }));
        flow.Results.RemoveCommand.Execute(null);
        await _rig.UntilAsync(() => flow.IsSummary);

        Assert.False(_rig.Files.Exists(Orphan));
        Assert.True(flow.Summary!.QuarantinedCount > 0);
        Assert.True(_rig.Files.Exists(UninstallRig.Discord + @"\Update.exe"));
        flow.DoneCommand.Execute(null);
        Assert.Same(_rig.Programs, _rig.Navigation.CurrentScreen);
    }

    [Fact]
    public async Task Declined_NothingStarts()
    {
        var lost = await FindAsync();

        var command = _rig.Coordinator.ExecuteLostAsync(lost);
        var question = await _rig.DialogAsync<ConfirmDialogViewModel>();
        Assert.True(_rig.Coordinator.IsBusy);
        question.CancelCommand.Execute(null);
        await command;

        Assert.False(_rig.Coordinator.IsBusy);
        Assert.Null(_rig.Coordinator.Flow);
        Assert.Equal(0, _rig.Scanner.Calls);
        Assert.Null(Toast);
        Assert.True(_rig.Files.Exists(Orphan));
    }

    /// <summary>The list on screen may be old: the folder is judged again after the answer.</summary>
    [Fact]
    public async Task InstalledAgainMeanwhile_IsLeftAlone_AndSaidSo()
    {
        var lost = await FindAsync();
        _rig.Add("orphan", "Orphan", Orphan, $"\"{Orphan}\\unins000.exe\"");

        await ConfirmAsync(lost);

        Assert.Equal(_rig.L.Format("Extras.Lost.NoLonger", "Orphan"), Toast);
        Assert.Null(_rig.Coordinator.Flow);
        Assert.Equal(0, _rig.Scanner.Calls);
        Assert.False(_rig.Coordinator.IsBusy);
    }

    /// <summary>Without the full list of programs nobody can tell whose the folder is.</summary>
    [Fact]
    public async Task ListOfProgramsCannotBeRead_NothingIsSearched_AndSaidSo()
    {
        var lost = await FindAsync();
        _rig.Registry.DenyAccess(RegistryHive.LocalMachine, RegistryView.Registry64, UninstallKeyBuilder.MachineRoot);

        await ConfirmAsync(lost);

        Assert.Equal(_rig.L["Extras.Lost.Error"], Toast);
        Assert.Null(_rig.Coordinator.Flow);
        Assert.True(_rig.Files.Exists(Orphan));
        Assert.False(_rig.Coordinator.IsBusy);
    }

    private async Task ConfirmAsync(LostProgram lost)
    {
        var command = _rig.Coordinator.ExecuteLostAsync(lost);
        UninstallRig.Click(await _rig.DialogAsync<ConfirmDialogViewModel>(), 0);
        await command;
        _rig.Ui.RunAll();
    }
}
