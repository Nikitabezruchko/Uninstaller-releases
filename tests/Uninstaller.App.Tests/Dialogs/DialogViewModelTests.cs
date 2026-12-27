using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;

namespace Uninstaller.App.Tests.Dialogs;

/// <summary>F-014 AC-6..AC-8 and S-12: the default button is never a dangerous one; Enter never confirms danger.</summary>
public sealed class DialogViewModelTests
{
    private readonly ILocalizer _l = LocalizationService.Shared;

    [Fact]
    public async Task ChoiceWithDangerousOption_DefaultIsThePrimaryOne_AndEnterChoosesIt_AC6()
    {
        var dialog = new ChoiceDialogViewModel<string>(
            _l, "t", "m", [new("quarantine", "To quarantine", "Can be undone", IsPrimary: true), new("delete", "Delete forever", "Irreversible", IsDanger: true)]);

        Assert.Equal("To quarantine", dialog.DefaultButton!.Label);
        Assert.False(dialog.DefaultButton.IsDanger);
        dialog.AcceptDefaultCommand.Execute(null);

        Assert.Equal("quarantine", (await dialog.Result)!.Value);
        Assert.Equal(2, dialog.Details.Count);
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
    public void TwoPrimaryOptions_AreAConfigurationError_AC8() =>
        Assert.Throws<ArgumentException>(() => new ChoiceDialogViewModel<int>(_l, "t", "m", [new(1, "A", IsPrimary: true), new(2, "B", IsPrimary: true)]));

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void ChoiceNeedsTwoOrThreeOptions(int count) =>
        Assert.Throws<ArgumentException>(() => new ChoiceDialogViewModel<int>(_l, "t", "m", [.. Enumerable.Range(0, count).Select(i => new ChoiceOption<int>(i, "o" + i))]));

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
        var dialog = new ChoiceDialogViewModel<int>(_l, "t", "m", [new(1, "A", IsDanger: true), new(2, "B")]);

        // Danger exists, so Cancel is the default; with a plain-only choice there is none.
        Assert.True(dialog.AcceptDefaultCommand.CanExecute(null));
        var plainOnly = new ChoiceDialogViewModel<int>(_l, "t", "m", [new(1, "A"), new(2, "B")]);
        Assert.False(plainOnly.AcceptDefaultCommand.CanExecute(null));
    }
}
