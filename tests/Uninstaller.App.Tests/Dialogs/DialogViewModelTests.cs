using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;

namespace Uninstaller.App.Tests.Dialogs;

/// <summary>F-014 AC-6..AC-8 and S-12: the default button is never a dangerous one; Enter never confirms danger.</summary>
public sealed class DialogViewModelTests
{
    private readonly ILocalizer _l = LocalizationService.Shared;

    /// <summary>The base class with any buttons: the real dialogs set theirs the same way.</summary>
    private sealed class Dialog : DialogViewModel<Choice<string>>
    {
        public Dialog(params (string Label, bool IsPrimary, bool IsDanger)[] options)
            : base("t", "m", null, null, null) =>
            SetButtons([
                .. options.Select(o => CreateButton(o.Label, () => Complete(new Choice<string>(o.Label)), o.IsPrimary, o.IsDanger)),
                CreateButton("Cancel", Cancel, isCancel: true)]);
    }

    [Fact]
    public async Task ChoiceWithDangerousOption_DefaultIsThePrimaryOne_AndEnterChoosesIt_AC6()
    {
        var dialog = new Dialog(("To quarantine", IsPrimary: true, IsDanger: false), ("Delete forever", IsPrimary: false, IsDanger: true));

        Assert.Equal("To quarantine", dialog.DefaultButton!.Label);
        dialog.AcceptDefaultCommand.Execute(null);

        Assert.Equal("To quarantine", (await dialog.Result)!.Value);
    }

    [Fact]
    public async Task DangerousConfirm_DefaultIsCancel_AndEnterReturnsNull_AC7()
    {
        var dialog = new ConfirmDialogViewModel(_l, "t", "m", "Delete", isDanger: true);

        Assert.True(dialog.DefaultButton!.IsCancel);
        Assert.True(dialog.Buttons[0].IsDanger);
        dialog.AcceptDefaultCommand.Execute(null);

        Assert.Null(await dialog.Result);
    }

    [Fact]
    public void Pick_NeverReturnsADangerousButton_AndHasNoDefaultWithoutASafeOne()
    {
        var command = new CommunityToolkit.Mvvm.Input.RelayCommand(() => { });
        var danger = new DialogButtonViewModel("Delete", IsPrimary: true, IsDanger: true, IsCancel: false, command);
        var plain = new DialogButtonViewModel("Other", IsPrimary: false, IsDanger: false, IsCancel: false, command);
        var cancel = new DialogButtonViewModel("Cancel", IsPrimary: false, IsDanger: false, IsCancel: true, command);

        Assert.Same(cancel, DialogDefaults.Pick([danger, cancel]));
        Assert.Null(DialogDefaults.Pick([danger, plain])); // no cancel button: no default
        Assert.Null(DialogDefaults.Pick([plain]));
        Assert.Null(DialogDefaults.Pick([]));
    }

    [Fact]
    public void AcceptDefault_WithoutADefaultButton_CannotExecute()
    {
        // Danger exists, so Cancel is the default; with a plain-only choice there is none.
        Assert.True(new Dialog(("A", false, IsDanger: true), ("B", false, false)).AcceptDefaultCommand.CanExecute(null));
        Assert.False(new Dialog(("A", false, false), ("B", false, false)).AcceptDefaultCommand.CanExecute(null));
    }
}
