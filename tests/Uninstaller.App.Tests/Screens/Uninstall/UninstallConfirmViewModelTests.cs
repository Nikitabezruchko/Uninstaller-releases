using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Uninstaller.App.Screens.Uninstall;
using Uninstaller.App.Tests.Screens.Inspector;
using Uninstaller.App.Tests.Screens.Programs;
using Uninstaller.App.Tests.Ui;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.App.Tests.Screens.Uninstall;

/// <summary>F-058: the confirmation dialog.</summary>
public sealed class UninstallConfirmViewModelTests
{
    private readonly ManualDispatcher _ui = new();
    private readonly IUninstallerCheck _check = Substitute.For<IUninstallerCheck>();

    public UninstallConfirmViewModelTests() => Answers(new UninstallerCheck(@"C:\Program Files\App X\unins000.exe", null));

    private void Answers(UninstallerCheck answer) =>
        _check.CheckAsync(Arg.Any<InstalledProgram>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(answer));

    private UninstallConfirmViewModel Create(
        ProgramTraits traits = ProgramTraits.None, AppLanguage language = AppLanguage.Ru,
        params IUninstallWarningProvider[] providers) =>
        new(InspectorRig.Program("App X", d => d with { Version = "1.2", Publisher = "Vendor" }, traits), _check, providers, _ui,
            ProgramTestData.Localizer(language), NullLogger.Instance);

    private async Task<UninstallConfirmViewModel> Checked(UninstallConfirmViewModel vm)
    {
        await vm.CheckAsync();
        _ui.RunAll();
        return vm;
    }

    private static bool CanRemove(UninstallConfirmViewModel vm) => vm.Buttons[1].Command.CanExecute(null);

    [Fact]
    public async Task AC01_14_ContentAndSafeDefault()
    {
        var vm = await Checked(Create());

        Assert.Equal("Удалить App X?", vm.Title);
        Assert.Equal("1.2 · Vendor", vm.Content.Card.Details);
        Assert.Equal(3, vm.Content.Actions.Count);
        Assert.EndsWith(@"unins000.exe", vm.Content.CommandText, StringComparison.Ordinal);
        Assert.Contains("удалит папку программы", Assert.Single(vm.Content.Warnings).Text, StringComparison.Ordinal); // F-057 (P-109)
        Assert.True(CanRemove(vm));
        Assert.Equal(["Отмена", "Удалить"], vm.Buttons.Select(b => b.Label));
        Assert.Same(vm.Buttons[0], vm.DefaultButton); // focus and Enter: "Cancel"
        vm.AcceptDefaultCommand.Execute(null);
        Assert.Null(await vm.Result);
    }

    [Fact]
    public async Task AC06_07_NoUninstaller_RemoveIsOff()
    {
        Answers(new UninstallerCheck(null, NativeReason.UnsupportedSource));

        var vm = await Checked(Create());

        var warning = Assert.Single(vm.Content.Warnings);
        Assert.True(warning.IsError);
        Assert.StartsWith("Удалить программу сейчас нельзя", warning.Text, StringComparison.Ordinal);
        Assert.Contains("пока не поддерживается", warning.Text, StringComparison.Ordinal);
        Assert.False(vm.Content.HasCommand);
        Assert.False(CanRemove(vm));
        vm.Buttons[1].Command.Execute(null);
        Assert.False(vm.Result.IsCompleted);
    }

    [Fact]
    public async Task F046_StorePackage_IsNamed_AndARefusalShowsItsReason()
    {
        UninstallConfirmViewModel Store() => new(
            InspectorRig.Program("Store App", d => d with { InstallerType = InstallerType.Store }), _check, [], _ui,
            ProgramTestData.Localizer(AppLanguage.Ru), NullLogger.Instance);

        Answers(new UninstallerCheck("Contoso.App_1.0.0.0_x64__abc", null));
        var ready = await Checked(Store());
        Answers(new UninstallerCheck(null, NativeReason.PackageUnavailable));
        var refused = await Checked(Store());

        Assert.StartsWith("Будет удалён пакет", ready.Content.CommandText, StringComparison.Ordinal);
        var warning = Assert.Single(refused.Content.Warnings);
        Assert.StartsWith("Удалить приложение сейчас нельзя", warning.Text, StringComparison.Ordinal);
        Assert.Contains("временно недоступно", warning.Text, StringComparison.Ordinal);
        Assert.False(CanRemove(refused));
    }

    [Fact]
    public async Task CheckFailure_IsTreatedAsNotFound()
    {
        _check.CheckAsync(Arg.Any<InstalledProgram>(), Arg.Any<CancellationToken>())
            .Returns<Task<UninstallerCheck>>(_ => throw new InvalidOperationException("boom"));

        var vm = await Checked(Create());

        Assert.Contains("ошибка проверки", Assert.Single(vm.Content.Warnings).Text, StringComparison.Ordinal);
        Assert.False(CanRemove(vm));
    }

    [Fact]
    public async Task AC08_09_10_SystemAndPluggableWarnings()
    {
        var provider = Substitute.For<IUninstallWarningProvider>();
        provider.GetWarningAsync(Arg.Any<InstalledProgram>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<string?>("plugged"));

        var system = await Checked(Create(ProgramTraits.NoLeftoverSearch, providers: provider));
        Assert.Contains(system.Content.Warnings, w => w.Text.Contains("системных компонентов", StringComparison.Ordinal));
        Assert.Contains(system.Content.Warnings, w => w.Text == "plugged");
        Assert.True(CanRemove(system));

    }

    private UninstallConfirmViewModel WithFallback(ForcedAssessment? answer, bool startFailedBefore = false, bool store = false) =>
        new(InspectorRig.Program("App X", d => store ? d with { InstallerType = InstallerType.Store } : d), _check, [], _ui, ProgramTestData.Localizer(AppLanguage.Ru),
            NullLogger.Instance, _ => answer is null ? throw new InvalidOperationException("boom") : Task.FromResult(answer), startFailedBefore);

    [Fact]
    public async Task F057_MissingUninstaller_TheSameButtonRemovesWithoutIt_AndTheDialogSaysSo()
    {
        Answers(new UninstallerCheck(null, NativeReason.MissingFile));

        var vm = await Checked(WithFallback(new ForcedAssessment(null, NativeAvailable: false)));

        var warning = Assert.Single(vm.Content.Warnings);
        Assert.False(warning.IsError);
        Assert.Contains("использовать нельзя: файл не существует", warning.Text, StringComparison.Ordinal);
        Assert.Equal(2, vm.Content.Actions.Count); // no "the uninstaller will run"
        Assert.Equal(["Отмена", "Удалить"], vm.Buttons.Select(b => b.Label));
        Assert.Same(vm.Buttons[0], vm.DefaultButton);
        Assert.True(CanRemove(vm));
        Assert.True(vm.WithoutUninstaller);
    }

    [Fact]
    public async Task F057_WorkingUninstaller_IsNeverSkipped()
    {
        var vm = await Checked(WithFallback(new ForcedAssessment(null, NativeAvailable: true)));

        Assert.True(CanRemove(vm));
        Assert.False(vm.WithoutUninstaller);
        Assert.Equal(3, vm.Content.Actions.Count);
    }

    /// <summary>Refused, contradictory (an uninstaller is there after all) or unknown: nothing can be started.</summary>
    [Theory]
    [InlineData(ForcedRefusal.Protected, false, false)]
    [InlineData(ForcedRefusal.Stale, false, false)]
    [InlineData(ForcedRefusal.Unclear, false, false)]
    [InlineData(null, true, false)]
    [InlineData(null, false, true)]
    public async Task F057_RefusedOrUnclearFallback_RemoveIsOff(ForcedRefusal? refusal, bool nativeAvailable, bool fails)
    {
        Answers(new UninstallerCheck(null, NativeReason.MissingFile));

        var vm = await Checked(WithFallback(fails ? null : new ForcedAssessment(refusal, nativeAvailable)));

        Assert.All(vm.Content.Warnings, w => Assert.True(w.IsError));
        Assert.False(CanRemove(vm));
        Assert.False(vm.WithoutUninstaller);
        Assert.Equal(3, vm.Content.Actions.Count);
    }

    [Fact]
    public async Task F057_StoreRefusal_IsNotRemovedByGuess()
    {
        Answers(new UninstallerCheck(null, NativeReason.PackageUnavailable));

        var vm = await Checked(WithFallback(new ForcedAssessment(ForcedRefusal.StoreUnavailable, false), store: true));

        Assert.StartsWith("Удалить приложение сейчас нельзя", Assert.Single(vm.Content.Warnings).Text, StringComparison.Ordinal);
        Assert.False(CanRemove(vm));
    }

    [Theory]
    [InlineData(LauncherRole.Launcher, true)]
    [InlineData(LauncherRole.Game, false)]
    public async Task Launcher_WarnsThatItsUninstallerMayDeleteTheGames(LauncherRole role, bool warns)
    {
        var program = InspectorRig.Program("App X", d => d with { LauncherRole = role });

        var text = await new LauncherWarning(ProgramTestData.Localizer(AppLanguage.Ru)).GetWarningAsync(program, TestContext.Current.CancellationToken);

        Assert.Equal(warns, text?.Contains("может удалить и установленные через него игры", StringComparison.Ordinal) ?? false);
    }

    [Fact]
    public async Task F057_AfterAFailedStart_TheUninstallerIsSkipped_AndTheReasonIsNamed()
    {
        var vm = await Checked(WithFallback(new ForcedAssessment(null, NativeAvailable: true), startFailedBefore: true));

        Assert.Contains("не запустился", Assert.Single(vm.Content.Warnings).Text, StringComparison.Ordinal);
        Assert.False(vm.Content.HasCommand);
        Assert.True(vm.WithoutUninstaller);
        Assert.True(CanRemove(vm));
    }

    [Fact]
    public async Task AC11_ShownWhileTheCheckRuns_AC13_English()
    {
        var pending = new TaskCompletionSource<UninstallerCheck>();
        _check.CheckAsync(Arg.Any<InstalledProgram>(), Arg.Any<CancellationToken>()).Returns(pending.Task);
        var vm = Create(language: AppLanguage.En);
        var check = vm.CheckAsync();

        Assert.Equal("Uninstall App X?", vm.Title);
        Assert.True(vm.Content.IsChecking);
        Assert.False(CanRemove(vm));

        pending.SetResult(new UninstallerCheck(@"C:\a\unins.exe", null));
        await check;
        _ui.RunAll();
        Assert.False(vm.Content.IsChecking);
        Assert.True(CanRemove(vm));
    }

    // F-060 AC-6 / FR-6: a cancellation that does not come from the dialog is a timeout = the failure of that one check.
    [Fact]
    public async Task F060_AC6_TimeoutOfTheUninstallerCheck_BlocksTheStartWithAnError()
    {
        _check.CheckAsync(Arg.Any<InstalledProgram>(), Arg.Any<CancellationToken>())
            .Returns<Task<UninstallerCheck>>(_ => throw new OperationCanceledException("timeout"));

        var vm = await Checked(Create());

        Assert.Contains("ошибка проверки", Assert.Single(vm.Content.Warnings).Text, StringComparison.Ordinal);
        Assert.False(vm.Content.IsChecking);
        Assert.False(CanRemove(vm));
    }

    [Fact]
    public async Task F060_AC6_TimeoutOfAWarning_DoesNotStopTheChecks()
    {
        var provider = Substitute.For<IUninstallWarningProvider>();
        provider.GetWarningAsync(Arg.Any<InstalledProgram>(), Arg.Any<CancellationToken>())
            .Returns<Task<string?>>(_ => throw new OperationCanceledException("timeout"));

        var vm = await Checked(Create(providers: provider));

        Assert.False(vm.Content.IsChecking);
        Assert.Contains("удалит папку программы", Assert.Single(vm.Content.Warnings).Text, StringComparison.Ordinal); // F-057 (P-109)
        Assert.True(CanRemove(vm)); // the uninstaller check still ran and was found
    }

    [Fact]
    public async Task F060_AC6_ClosedDialog_IsNotUpdated()
    {
        var pending = new TaskCompletionSource<UninstallerCheck>();
        _check.CheckAsync(Arg.Any<InstalledProgram>(), Arg.Any<CancellationToken>()).Returns(pending.Task);
        var vm = Create();
        var check = vm.CheckAsync();

        vm.Buttons[0].Command.Execute(null); // Cancel closes the dialog
        pending.SetResult(new UninstallerCheck(@"C:\a\unins.exe", null));
        await check;
        _ui.RunAll();

        Assert.True(vm.Content.IsChecking);
        Assert.False(CanRemove(vm));
    }
}
