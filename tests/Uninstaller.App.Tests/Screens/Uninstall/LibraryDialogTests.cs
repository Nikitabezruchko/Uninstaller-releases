using Microsoft.Extensions.Logging.Abstractions;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Uninstall;
using Uninstaller.App.Tests.Screens.Programs;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.App.Tests.Screens.Uninstall;

/// <summary>F-069 FR-2, FR-3: the library question and the list of games (S-17: only view models, nothing is started).</summary>
public sealed class LibraryDialogTests
{
    private readonly ILocalizer _l = ProgramTestData.Localizer(AppLanguage.Ru);

    private LibraryQuestionViewModel Question(bool incomplete = false, long known = 3L << 30) =>
        new(new LibraryQuestion(2, known, incomplete), "Steam", _l, NullLogger.Instance);

    private GameChoiceViewModel Choice(int count = 500) => new(
        Enumerable.Range(0, count).Select(i => new LibraryGame(new ProgramId($"g{i}"), $"Game {i}", i % 2 == 0 ? i : null)), _l, NullLogger.Instance);

    [Fact]
    public async Task AC02_KeepIsTheDefaultAnswer_EscapeAndChooseAreDistinct()
    {
        var byEnter = Question();
        Assert.Equal("Продолжить без выбора игр", byEnter.DefaultButton!.Label);
        byEnter.AcceptDefaultCommand.Execute(null);
        Assert.Equal(LibraryAnswer.Keep, (await byEnter.Result)!.Value);

        var closed = Question();
        closed.CancelCommand.Execute(null);
        Assert.Null(await closed.Result); // the flow turns "no answer" into "keep"

        var choose = Question();
        choose.Buttons.Single(b => !b.IsCancel).Command.Execute(null);
        Assert.Equal(LibraryAnswer.Choose, (await choose.Result)!.Value);
    }

    [Fact]
    public void AC01_TextHasTheCountAndTheSize_AnUnknownSizeIsNeverClaimed()
    {
        Assert.Contains("игр: 2", Question().Message, StringComparison.Ordinal);
        Assert.Contains(_l.FormatSize(3L << 30), Question().Message, StringComparison.Ordinal);
        Assert.Contains("не менее", Question(incomplete: true).Message, StringComparison.Ordinal);
        Assert.Contains("размер неизвестен", Question(incomplete: true, known: 0).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AC03_NothingIsCheckedAtTheStart_ConfirmIsOffUntilSomethingIsChecked_BackReturns()
    {
        var dialog = Choice();
        Assert.Equal(500, dialog.Content.Items.Count);
        Assert.Equal(0, dialog.Content.CheckedCount);
        var confirm = dialog.Buttons.Single(b => b.IsPrimary);
        Assert.Equal("Удалить лаунчер и 0 игр", confirm.Label);
        Assert.False(confirm.Command.CanExecute(null));
        Assert.Equal("Назад", dialog.DefaultButton!.Label); // Enter is never the removal

        dialog.Content.Items[3].IsChecked = true;
        dialog.Content.Items[7].IsChecked = true;
        var confirmTwo = dialog.Buttons.Single(b => b.IsPrimary);
        Assert.Equal("Удалить лаунчер и 2 игр", confirmTwo.Label);
        Assert.True(confirmTwo.Command.CanExecute(null));
        confirmTwo.Command.Execute(null);
        var chosen = (await dialog.Result)!.Value;
        Assert.Equal(["g3", "g7"], chosen.Chosen!.Select(g => g.Value));

        var back = Choice();
        back.DefaultButton!.Command.Execute(null);
        Assert.True((await back.Result)!.Value.IsBack);

        var closed = Choice();
        closed.CancelCommand.Execute(null);
        Assert.Null(await closed.Result); // closing keeps the games
    }

    [Fact]
    public void SelectAllIsAnExplicitClick()
    {
        var dialog = Choice(5);

        dialog.Content.SelectAllCommand.Execute(null);

        Assert.Equal(5, dialog.Content.CheckedCount);
        Assert.Equal("Удалить лаунчер и 5 игр", dialog.Buttons.Single(b => b.IsPrimary).Label);
    }
}
