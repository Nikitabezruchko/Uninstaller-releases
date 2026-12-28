using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Programs;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.App.Screens.Uninstall;

public sealed class ProcessQuestionViewModel : DialogViewModel<Choice<ProcessAnswer>>
{
    public ProcessQuestionViewModel(IEnumerable<ProcessInstance> processes, bool offerClose, ILocalizer l, ILogger log)
        : base(l["Flow.Process.Title"], (offerClose ? l["Flow.Process.Warning"] : l["Flow.Process.Remaining"] + " " + l["Flow.Process.TerminateWarning"]) + "\n\n" +
            string.Join(Environment.NewLine, processes.Select(p => $"{p.Path} (PID {p.Pid})")),
            DialogSeverity.Warning, null, log)
    {
        var skip = CreateButton(l["Flow.Process.Skip"], () => Complete(new Choice<ProcessAnswer>(ProcessAnswer.ContinueWithoutClosing)));
        var cancel = CreateButton(l["Dialog.Cancel"], Cancel, isCancel: true);
        if (offerClose)
        {
            SetButtons(CreateButton(l["Flow.Process.Close"], () => Complete(new Choice<ProcessAnswer>(ProcessAnswer.CloseListed))), skip, cancel);
        }
        else
        {
            // F-047 FR-5: never the default, so neither Enter nor Esc presses it.
            SetButtons(
                CreateButton(l["Flow.Process.Recheck"], () => Complete(new Choice<ProcessAnswer>(ProcessAnswer.Recheck))),
                CreateButton(l["Flow.Process.Terminate"], () => Complete(new Choice<ProcessAnswer>(ProcessAnswer.Terminate)), isDanger: true),
                skip, cancel);
        }

        SetDefaultButton(cancel);
    }
}

/// <summary>F-061 FR-5: the question about a doubtful outcome of the uninstaller. No default button; closing it means "Finish".</summary>
public sealed class UninstallerQuestionViewModel : DialogViewModel<Choice<UninstallerResultAnswer>>
{
    /// <param name="canSearch">False in a batch (F-076 FR-5): the leftovers of a program whose removal is not confirmed are not searched there.</param>
    public UninstallerQuestionViewModel(NativeResult result, ILocalizer l, ILogger log, bool canSearch = true)
        : base(l["Question.Title"], Text(result, l), DialogSeverity.Warning, null, log)
    {
        var recheck = CreateButton(l["Question.Recheck"], () => Answer(UninstallerResultAnswer.RecheckEntry));
        var finish = CreateButton(l["Question.Finish"], () => Answer(UninstallerResultAnswer.Finish), isCancel: true);
        SetButtons(canSearch
            ? [recheck, CreateButton(l["Question.Search"], () => Answer(UninstallerResultAnswer.SearchLeftovers)), finish]
            : [recheck, finish]);
        SetDefaultButton(null);
    }

    private void Answer(UninstallerResultAnswer answer) => Complete(new Choice<UninstallerResultAnswer>(answer));

    private static string Text(NativeResult result, ILocalizer l)
    {
        if (result.Program.Data.InstallerType == InstallerType.Store)
        {
            var package = l[$"Question.Store.{result.Outcome}"];
            return result.SystemError is { } error ? $"{package} {l.Format("Question.Code", $"0x{error:X8}")}" : package;
        }

        var text = l[result.Program.Data.InstallerType.IsPackage() && result.Outcome == NativeOutcome.Unconfirmed
            ? "Question.Package.Unconfirmed" : $"Question.{result.Outcome}"];
        return result.ExitCode is { } code ? $"{text} {l.Format("Question.Code", code)}" : text;
    }
}

/// <summary>F-061 FR-11: "close the application?" — Enter and Esc stay.</summary>
public sealed class CloseDuringUninstallViewModel : DialogViewModel<DialogAck>
{
    public CloseDuringUninstallViewModel(bool removing, ILocalizer l, ILogger log)
        : base(l["Close.Title"], l[removing ? "Close.Removing" : "Close.Message"], DialogSeverity.Warning, null, log)
    {
        var stay = CreateButton(l[removing ? "Close.Continue" : "Close.Stay"], Cancel, isCancel: true);
        SetButtons(stay, CreateButton(l[removing ? "Close.StopAndClose" : "Close.Close"], () => Complete(DialogAck.Instance), isPrimary: true));
        SetDefaultButton(stay);
    }
}

/// <summary>F-060: the text of a size estimate — "1.2 GB", "5 MB (known part)" or "size unknown".</summary>
public static class SpaceText
{
    public static string Format(SpaceFigure figure, ILocalizer l) => figure.Completeness switch
    {
        SpaceCompleteness.Unknown => l["Space.Unknown"],
        SpaceCompleteness.KnownPart => l.Format("Space.KnownPart", l.FormatSize(figure.Bytes)),
        _ => l.FormatSize(figure.Bytes),
    };
}

/// <summary>
/// F-055 FR-2 / F-060 FR-1: "quarantine or delete permanently?" with the estimates of BOTH answers before the answer. Quarantine is the
/// default button; Esc and closing mean quarantine. The text says that only single files are deleted permanently (SAFETY S-12).
/// </summary>
public sealed class PermanentDeleteQuestionViewModel : DialogViewModel<Choice<PermanentDeleteAnswer>>
{
    public PermanentDeleteQuestionViewModel(PermanentDeleteQuestion question, ILocalizer l, ILogger log)
        : base(l["Permanent.Title"], Text(question, l), DialogSeverity.Warning, null, log)
    {
        var quarantine = CreateButton(l["Permanent.Quarantine"], () => Answer(PermanentDeleteAnswer.Quarantine), isPrimary: true);
        var permanent = CreateButton(l["Permanent.Permanent"], () => Answer(PermanentDeleteAnswer.Permanent), isDanger: true);
        SetButtons(quarantine, permanent, CreateButton(l["Permanent.Later"], Cancel, isCancel: true));
        SetDefaultButton(quarantine);
    }

    private void Answer(PermanentDeleteAnswer answer) => Complete(new Choice<PermanentDeleteAnswer>(answer));

    internal static string Text(PermanentDeleteQuestion q, ILocalizer l) => l.Format("Permanent.Message",
        SpaceText.Format(new SpaceFigure(q.Assessment.KnownBytes, q.Assessment.IsIncomplete ? SpaceCompleteness.KnownPart : SpaceCompleteness.Exact), l),
        SpaceText.Format(q.Quarantine.Now, l), SpaceText.Format(q.Quarantine.AfterPurge, l),
        SpaceText.Format(q.Permanent.Now, l), SpaceText.Format(q.Permanent.AfterPurge, l));
}

/// <summary>
/// F-069 FR-2: "keep the games or choose some to remove with the launcher?" "Keep the games" is the default button (Enter); Esc, the cross
/// and a cancelled token are the same answer.
/// </summary>
public sealed class LibraryQuestionViewModel : DialogViewModel<Choice<LibraryAnswer>>
{
    public LibraryQuestionViewModel(LibraryQuestion question, string launcherName, ILocalizer l, ILogger log)
        : base(l["Library.Title"], l.Format("Library.Message", launcherName, question.Count, SizeText(question, l)), DialogSeverity.Info, null, log)
    {
        var keep = CreateButton(l["Library.Keep"], () => Complete(new Choice<LibraryAnswer>(LibraryAnswer.Keep)), isPrimary: true, isCancel: true);
        var choose = CreateButton(l["Library.Choose"], () => Complete(new Choice<LibraryAnswer>(LibraryAnswer.Choose)));
        SetButtons(keep, choose);
        SetDefaultButton(keep);
    }

    /// <summary>An unknown size is "at least X" (or "unknown" when nothing is known): the question never claims more than it knows.</summary>
    internal static string SizeText(LibraryQuestion question, ILocalizer l) => question.SizeIncomplete
        ? question.KnownBytes > 0 ? l.Format("Library.Size.AtLeast", l.FormatSize(question.KnownBytes)) : l["Library.Size.Unknown"]
        : l.FormatSize(question.KnownBytes);
}

/// <summary>A game of the choice list (F-069 FR-3).</summary>
public sealed partial class GameChoiceItem(LibraryGame game, ILocalizer l, Action changed) : ObservableObject
{
    [ObservableProperty]
    private bool _isChecked;

    public LibraryGame Game { get; } = game;

    public string Name => Game.Name;

    public string SizeText { get; } = game.SizeBytes is { } size ? l.FormatSize(size) : RowFormatter.Unknown;

    partial void OnIsCheckedChanged(bool value) => changed();
}

/// <summary>The list of the choice dialog. Nothing is checked at the start; "Select all" is an explicit click (F-069 FR-3).</summary>
public sealed partial class GameChoiceBody : ObservableObject
{
    private readonly ILocalizer _l;

    [ObservableProperty]
    private string _countText = string.Empty;

    public GameChoiceBody(IEnumerable<LibraryGame> games, ILocalizer l, Action changed)
    {
        _l = l;
        Items = [.. games.Select(g => new GameChoiceItem(g, l, () =>
        {
            Refresh();
            changed();
        }))];
        Refresh();
    }

    public IReadOnlyList<GameChoiceItem> Items { get; }

    public string Intro => _l["Library.Choice.Message"];

    public string SelectAllText => _l["Library.Choice.SelectAll"];

    public int CheckedCount => Items.Count(i => i.IsChecked);

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var item in Items)
        {
            item.IsChecked = true;
        }
    }

    private void Refresh()
    {
        CountText = _l.Format("Library.Choice.Selected", CheckedCount, Items.Count);
        OnPropertyChanged(nameof(CheckedCount));
    }
}

/// <summary>The result of the choice dialog: back to the question, or the chosen games.</summary>
public sealed record GameChoiceResult(GameChoice Value);

/// <summary>
/// F-069 FR-3: the list of games with check boxes (virtualized), none checked. "Back" returns to the question; the remove button says how many
/// games it will remove and is off while none is checked. Enter is "Back" — never the removal; Esc and closing keep the games.
/// </summary>
public sealed class GameChoiceViewModel : DialogViewModel<GameChoiceResult>
{
    private readonly ILocalizer _l;
    private readonly GameChoiceBody _body;
    private readonly DialogButtonViewModel _back;
    private readonly RelayCommand _confirm;

    public GameChoiceViewModel(IEnumerable<LibraryGame> games, ILocalizer l, ILogger log)
        : base(l["Library.Choice.Title"], null, null, null, log)
    {
        _l = l;
        _body = new GameChoiceBody(games, l, UpdateButtons);
        Body = _body;
        _back = CreateButton(l["Library.Choice.Back"], () => Complete(new GameChoiceResult(GameChoice.Back)), isCancel: true);
        _confirm = new RelayCommand(
            () =>
            {
                if (_body.CheckedCount > 0)
                {
                    Complete(new GameChoiceResult(GameChoice.Of([.. _body.Items.Where(i => i.IsChecked).Select(i => i.Game.Id)])));
                }
            },
            () => _body.CheckedCount > 0);
        UpdateButtons();
    }

    public GameChoiceBody Content => _body;

    private void UpdateButtons()
    {
        SetButtons(_back, new DialogButtonViewModel(_l.Format("Library.Choice.Confirm", _body.CheckedCount), IsPrimary: true, IsDanger: false, IsCancel: false, _confirm));
        SetDefaultButton(_back);
        _confirm.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(Buttons));
    }
}
