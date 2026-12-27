using Microsoft.Extensions.Logging;
using NSubstitute;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Screens.Inspector;
using Uninstaller.App.Tests.Localization;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Uninstall;
using static Uninstaller.App.Tests.Screens.Programs.ProgramTestData;

namespace Uninstaller.App.Tests.Screens.Inspector;

/// <summary>F-025 AC-1, AC-7…AC-18. Every system action goes to fakes (S-17): nothing is opened, nothing is removed.</summary>
[Collection(CultureCollection.Name)]
public sealed class InspectorViewModelTests : IDisposable
{
    private readonly CultureScope _culture = new();
    private readonly InspectorRig _rig = new(Localizer(AppLanguage.En));

    public void Dispose()
    {
        _rig.Dispose();
        _culture.Dispose();
    }

    private InspectorViewModel Vm => _rig.Vm;

    [Fact]
    public async Task ShowsVerifiedInstaller()
    {
        var program = At("p", null);
        _rig.Installer.InspectAsync(program, Arg.Any<CancellationToken>()).Returns(new InstallerInfo(InstallerFamily.Burn, true));
        await _rig.SelectAsync(program);
        Assert.Contains(Vm.Facts!.Metrics, m => m.Value == "WiX Burn");
    }

    private static InstalledProgram At(string id, string? folder, Func<ProgramData, ProgramData>? more = null) =>
        InspectorRig.Program(id, d => (more?.Invoke(d) ?? d) with { InstallLocation = folder is null ? null : new RegText(folder, false) });

    private InstalledProgram WithUrl(string value) => InspectorRig.Program("u" + value.GetHashCode(), d => d with { UrlInfoAbout = value });

    [Fact]
    public void NoSelection_IsTheEmptyState_AC1()
    {
        Assert.False(Vm.HasProgram);
        Assert.Null(Vm.Facts);
        Assert.Equal("Select a program in the list", Vm.EmptyText);
        Assert.False(Vm.CanOpenFolder);
    }

    [Fact]
    public async Task OpenFolder_ExistingFolder_CallsTheShell_AC7()
    {
        _rig.System.FileSystem.AddDirectory(@"C:\Apps\Foo");
        await _rig.SelectAsync(At("a", @"C:\Apps\Foo"));
        Assert.True(Vm.CanOpenFolder);

        await Vm.OpenFolderCommand.ExecuteAsync(null);

        Assert.Equal([@"C:\Apps\Foo"], _rig.Shell.OpenedFolders);
    }

    [Fact]
    public async Task OpenFolder_FileMissingOrUnspecified_IsUnavailable_AndNeverCallsTheShell_AC8()
    {
        _rig.System.FileSystem.AddDirectory(@"C:\Apps\Foo").AddFile(@"C:\Apps\Foo\foo.exe");

        foreach (var location in new[] { @"C:\Apps\Foo\foo.exe", @"C:\Apps\Missing", null })
        {
            await _rig.SelectAsync(At("p" + location, location));
            Assert.False(Vm.CanOpenFolder);
            Assert.False(Vm.OpenFolderCommand.CanExecute(null));
            await Vm.OpenFolderCommand.ExecuteAsync(null); // even forced, it opens nothing
        }

        Assert.Equal(0, _rig.Shell.CallCount);
    }

    [Fact]
    public async Task OpenSite_Https_AndBareHost_AC9_AC10()
    {
        await _rig.SelectAsync(WithUrl("https://discord.com"));
        await Vm.OpenSiteCommand.ExecuteAsync(null);
        await _rig.SelectAsync(WithUrl("www.example.com"));
        await Vm.OpenSiteCommand.ExecuteAsync(null);

        Assert.Equal(["https://discord.com/", "https://www.example.com/"], _rig.Shell.OpenedUrls.Select(u => u.AbsoluteUri));
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\cmd.exe")]
    [InlineData("file:///C:/x.exe")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ms-settings:")]
    [InlineData(@"\\srv\share\x.exe")]
    [InlineData("calc")]
    public async Task OpenSite_NotAWebAddress_IsUnavailable_AC11(string value)
    {
        await _rig.SelectAsync(WithUrl(value));

        Assert.False(Vm.CanOpenSite);
        await Vm.OpenSiteCommand.ExecuteAsync(null);
        Assert.Equal(0, _rig.Shell.CallCount);
    }

    [Fact]
    public async Task ShellFailure_IsLogged_AndShownInADialog_TheAppGoesOn_AC14()
    {
        _rig.System.FileSystem.AddDirectory(@"C:\Apps\Foo");
        await _rig.SelectAsync(At("a", @"C:\Apps\Foo"));
        _rig.Shell.Failure = new SystemIoException(IoErrorKind.Other, "x");

        await Vm.OpenFolderCommand.ExecuteAsync(null);
        _rig.Ui.RunAll();

        Assert.Contains(_rig.Log.Entries, e => e.Level == LogLevel.Error);
        await _rig.Dialogs.Received(1).ShowAsync(Arg.Is<DialogViewModel<DialogAck>>(d => d.Title == "Could not open"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RemoveButton_WithoutAHandler_IsDisabled_AndDoesNothingEvenWhenForced_AC15_AC16()
    {
        await _rig.SelectAsync(At("a", null));

        Assert.False(Vm.RemoveCommand.CanExecute(null));
        Assert.Equal("Will be available in the next version", Vm.RemoveTip);
        _rig.Dialogs.ClearReceivedCalls();
        var logged = _rig.Log.Entries.Count;

        await Vm.RemoveCommand.ExecuteAsync(null);
        _rig.Ui.RunAll();

        Assert.Empty(_rig.Dialogs.ReceivedCalls());
        Assert.Equal(logged, _rig.Log.Entries.Count);
        Assert.Equal(0, _rig.Shell.CallCount);
    }

    private sealed class Handler(Func<InstalledProgram, bool> can) : IRemoveActionHandler
    {
        public List<InstalledProgram> Executed { get; } = [];

        public bool CanExecute(InstalledProgram p) => can(p);

        public Task ExecuteAsync(InstalledProgram p)
        {
            Executed.Add(p);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task RegisteredRemoveHandler_EnablesItsButton_AC17()
    {
        var handler = new Handler(_ => true);
        using var rig = new InspectorRig(Localizer(AppLanguage.En), remove: handler);
        var program = At("a", null);

        await rig.SelectAsync(program);

        Assert.True(rig.Vm.RemoveCommand.CanExecute(null));
        await rig.Vm.RemoveCommand.ExecuteAsync(null);
        Assert.Same(program, Assert.Single(handler.Executed));
    }

    /// <summary>An empty (not null) tooltip text is shown by WPF as a blank box over the button.</summary>
    [Fact]
    public async Task AvailableRemovalButton_HasNoTooltipAtAll()
    {
        using var rig = new InspectorRig(Localizer(AppLanguage.En), new Handler(_ => true));

        await rig.SelectAsync(At("a", null));

        Assert.Null(rig.Vm.RemoveTip);
    }

    [Fact]
    public async Task NewSnapshotOfTheSameProgram_UpdatesTheFacts_KeepsTheState_AndARemovedProgramEmptiesThePanel_AC18()
    {
        _rig.System.FileSystem.AddDirectory(@"C:\Apps\Foo");
        var first = At("a", @"C:\Apps\Foo");
        await _rig.SelectAsync(first);
        Assert.Contains(Vm.Facts!.Metrics, m => m.Label == "Size" && m.Value == "—");

        await _rig.SelectAsync(first with { Data = first.Data with { SizeBytes = 3L << 30 } });

        Assert.Contains(Vm.Facts!.Metrics, m => m.Label == "Size" && m.Value == "3.0 GB");
        Assert.True(Vm.CanOpenFolder); // no flicker: the folder check of the same folder was not repeated
        await _rig.SelectAsync(null);
        Assert.False(Vm.HasProgram);
        Assert.Null(Vm.Facts);
    }

    [Fact]
    public async Task SelectingAnotherProgram_DisablesTheFolderUntilItsCheckIsDone_NFR1()
    {
        _rig.System.FileSystem.AddDirectory(@"C:\Apps\Foo");
        await _rig.SelectAsync(At("a", @"C:\Apps\Foo"));
        Assert.True(Vm.CanOpenFolder);

        _rig.Selection.Set(At("b", @"C:\Apps\Foo"));

        Assert.False(Vm.CanOpenFolder); // not before the background check says so
        await Vm.WhenIdleAsync();
        _rig.Ui.RunAll();
        Assert.True(Vm.CanOpenFolder);
    }
}
