using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Screens.Categories;
using Uninstaller.App.Screens.Quarantine;
using Uninstaller.App.Tests.Screens.Quarantine;
using Uninstaller.App.Tests.Ui;
using Uninstaller.Core.Settings;
using Uninstaller.Testing;
using Uninstaller.App.Screens.Uninstall;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.App.Tests.Screens.Uninstall;

/// <summary>F-058 and F-061 through the ViewModels on the real workflow over the fakes (S-17).</summary>
public sealed class UninstallFlowTests : IDisposable
{
    private readonly UninstallRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private bool Exists(string path) => _rig.Files.Exists(path);

    private bool UserKeyExists() => _rig.Registry.KeyExists(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Discord");

    private async Task<UninstallFlowViewModel> ResultsAsync()
    {
        var flow = await _rig.DiscordAndSteam().StartFlowAsync("Discord");
        await _rig.UntilAsync(() => flow.IsSelection);
        return flow;
    }

    private async Task SummaryAsync(UninstallFlowViewModel flow) => await _rig.UntilAsync(() => flow.IsSummary);

    [Fact]
    public async Task BUG07701_StoppedWithQuarantineOff_TheSummaryLeadsToTheQuarantineScreen()
    {
        _rig.Settings = _rig.Settings with { UseFileQuarantine = false };
        QuarantineRequest? asked = null;
        _rig.Coordinator.QuarantineRequested += request => asked = request;
        var quarantine = new QuarantineRig();
        var screen = new QuarantineScreenViewModel(quarantine.Store, quarantine.Restore, quarantine.Requarantine, quarantine.Catalog, quarantine.Dialogs,
            quarantine.L, NullLogger<QuarantineScreenViewModel>.Instance);
        using var categories = new ProgramCategoriesViewModel(Substitute.For<ISettingsStore>(), quarantine.L,
            new ImmediateDispatcher(), new ListLogger<ProgramCategoriesViewModel>());
        using var nav = new QuarantineNavViewModel(_rig.Navigation, _rig.Shell, screen, new QuarantineInspectorViewModel(screen),
            categories, quarantine.L, removal: _rig.Coordinator);
        var flow = await ResultsAsync();
        _rig.ItemGate = new TaskCompletionSource();
        flow.Results!.RemoveCommand.Execute(null);
        await _rig.UntilAsync(() => flow.StopRemovalCommand.CanExecute(null) && _rig.ItemsStarted == 1);
        flow.StopRemovalCommand.Execute(null);
        _rig.ItemGate.SetResult();
        await SummaryAsync(flow);

        Assert.True(flow.Summary!.HasKept);
        flow.Summary.ShowKeptCommand!.Execute(null);

        Assert.False(asked!.Erase);
        Assert.NotEmpty(asked.Operations);
        Assert.Null(_rig.Coordinator.Flow);
        Assert.Same(screen, _rig.Navigation.CurrentScreen);
    }

    [Fact]
    public void RelatedSoftwareStepIsHiddenUntilItRuns()
    {
        var step = new FlowStepItem("games", "Related software");
        Assert.False(step.IsVisible);
        step.State = StepState.Running;
        Assert.True(step.IsVisible);
        step.State = StepState.Done;
        Assert.True(step.IsVisible);
        step.State = StepState.Skipped;
        Assert.False(step.IsVisible);
        step.SkippedByUser = true;
        Assert.True(step.IsVisible);
    }

    [Theory]
    [InlineData(0, ProcessAnswer.ContinueWithoutClosing)]
    [InlineData(1, ProcessAnswer.Retry)]
    [InlineData(-1, ProcessAnswer.Cancel)]
    public async Task OnlyFailedProcessesPromptForSkipOrRetry(int button, ProcessAnswer expected)
    {
        IUninstallInteraction interaction = await ResultsAsync();
        var process = new ProcessInstance(42, 10, 1, "user", @"C:\Zephyr\Zephyr.exe");
        var answer = interaction.AskAsync(new ProcessesRemainingQuestion([process]), UninstallRig.Ct);
        var dialog = await _rig.DialogAsync<ProcessQuestionViewModel>();
        Assert.Equal(2, dialog.Buttons.Count);
        Assert.Equal("Zephyr.exe", Assert.IsType<ProcessQuestionBody>(dialog.Body).Executables);
        if (button < 0)
        {
            dialog.CancelCommand.Execute(null);
        }
        else
        {
            UninstallRig.Click(dialog, button);
        }

        await _rig.UntilAsync(() => answer.IsCompleted);
        Assert.Equal(expected, await answer);
    }

    [Theory]
    [InlineData(false, ProcessAnswer.Retry)]
    [InlineData(true, ProcessAnswer.Cancel)]
    public async Task ProcessesEndingByThemselves_CloseThePrompt_ButNeverOverturnACancel(bool cancelFirst, ProcessAnswer expected)
    {
        IUninstallInteraction interaction = await ResultsAsync();
        using var ended = new CancellationTokenSource();
        var process = new ProcessInstance(42, 10, 1, "user", @"C:\Zephyr\Zephyr.exe");
        var answer = interaction.AskAsync(new ProcessesRemainingQuestion([process], ended.Token), UninstallRig.Ct);
        var dialog = await _rig.DialogAsync<ProcessQuestionViewModel>();
        if (cancelFirst)
        {
            dialog.CancelCommand.Execute(null);
        }

        await ended.CancelAsync();
        await _rig.UntilAsync(() => answer.IsCompleted);
        Assert.Equal(expected, await answer);
    }

    /// <summary>F-069: closing a question of the workflow is its careful answer — no game is lost.</summary>
    [Fact]
    public async Task ClosedQuestions_AreAnsweredCarefully()
    {
        IUninstallInteraction interaction = await ResultsAsync();
        var library = new LibraryQuestion(3, 1024, SizeIncomplete: false);

        Assert.Equal(LibraryAnswer.Keep, await AnswerAsync<LibraryQuestionViewModel, LibraryAnswer>(interaction.AskAsync(library, UninstallRig.Ct), Close));
        Assert.Same(GameChoice.Closed, await AnswerAsync<GameChoiceViewModel, GameChoice>(interaction.ChooseGamesAsync(new GameChoiceRequest([]), UninstallRig.Ct), Close));
        Assert.Equal(ProcessAnswer.Cancel, await interaction.AskAsync(new UnknownQuestion(), UninstallRig.Ct)); // nobody is asked what the screen cannot show

        static void Close(DialogViewModel dialog) => dialog.CancelCommand.Execute(null);
    }

    private sealed record UnknownQuestion() : UninstallQuestion<ProcessAnswer>(ProcessAnswer.Cancel);

    private async Task<TAnswer> AnswerAsync<TDialog, TAnswer>(Task<TAnswer> asked, Action<TDialog> press)
        where TDialog : DialogViewModel
    {
        press(await _rig.DialogAsync<TDialog>());
        await _rig.UntilAsync(() => asked.IsCompleted);
        return await asked;
    }

    [Fact]
    public async Task F058_AC02_05_CancelStartsNothing_AC04_DoubleRemoveRunsOnce()
    {
        _rig.DiscordAndSteam();
        var (dialog, command) = await _rig.PressRemoveAsync("Discord");
        Assert.False(_rig.Inspector.RemoveCommand.CanExecute(null));

        dialog.CancelCommand.Execute(null); // the cross and Esc
        await command;

        Assert.Null(_rig.Coordinator.Flow);
        Assert.Empty(_rig.Runner.Calls);
        Assert.Empty(_rig.Journal.Entries);
        Assert.Same(_rig.Programs, _rig.Navigation.CurrentScreen);

        var (second, again) = await _rig.PressRemoveAsync("Discord");
        UninstallRig.Click(second, 1);
        UninstallRig.Click(second, 1);
        await again;
        await _rig.UntilAsync(() => _rig.Flow.IsSelection);

        Assert.Single(_rig.Runner.Calls);
        Assert.Same(_rig.Flow, _rig.Navigation.CurrentScreen);
    }

    [Fact]
    public async Task F061_AC19_Discord_EndToEnd_AC01_02_13()
    {
        var flow = await _rig.DiscordAndSteam().StartFlowAsync("Discord");
        var questions = 0;
        _rig.Host.PropertyChanged += (_, _) => questions += _rig.Host.Current is UninstallerQuestionViewModel ? 1 : 0;
        Assert.False(_rig.Shell.IsSidebarEnabled);
        Assert.IsType<UninstallFlowPanel>(_rig.Shell.InspectorContent);
        Assert.Equal(["prepare", "uninstaller", "scan", "selection", "removal", "summary"], flow.Steps.Select(s => s.Id));

        var order = new List<string>();
        foreach (var step in flow.Steps)
        {
            step.PropertyChanged += (s, _) =>
            {
                var item = (FlowStepItem)s!;
                if (item.State == StepState.Running && !order.Contains(item.Id))
                {
                    order.Add(item.Id);
                }

                Assert.True(flow.Steps.Count(x => x.State == StepState.Running) <= 1);
            };
        }

        await _rig.UntilAsync(() => flow.IsSelection);
        var results = flow.Results!;
        Assert.DoesNotContain(results.Rows, r => r.IsSelectable && r.Name.Contains("Steam", StringComparison.OrdinalIgnoreCase));
        results.RemoveCommand.Execute(null);
        await SummaryAsync(flow);

        Assert.Equal(["prepare", "uninstaller", "scan", "selection", "removal"], order);
        Assert.Equal(0, questions);
        Assert.False(Exists(UninstallRig.DiscordData));
        Assert.False(UserKeyExists());
        Assert.True(Exists(UninstallRig.Game + @"\discord-rpc.dll"));
        Assert.True(Exists(UninstallRig.Steam + @"\steam.exe"));
        Assert.Equal("Discord удалена", flow.Summary!.Title);
        Assert.Equal(2, flow.Summary.QuarantinedCount);
        var kinds = _rig.Journal.Entries.Select(e => e.Kind).ToList();
        Assert.Equal(JournalActionKind.WorkflowStarted, kinds[0]);
        Assert.True(kinds.IndexOf(JournalActionKind.UninstallerStarted) < kinds.IndexOf(JournalActionKind.RemovalStarted));
        Assert.Equal(JournalActionKind.WorkflowFinished, kinds[^1]);
        Assert.Equal("Completed", _rig.Journal.Entries[^1].Data["end"]);

        flow.DoneCommand.Execute(null);
        Assert.Same(_rig.Programs, _rig.Navigation.CurrentScreen);
        Assert.Equal(1, _rig.Programs.Refreshes);
        Assert.True(_rig.Shell.IsSidebarEnabled);
        Assert.Same(_rig.Inspector, _rig.Shell.InspectorContent);
        Assert.DoesNotContain(_rig.Catalog.Current.Programs, p => p.DisplayName == "Discord");
        _rig.Selection.Set(_rig.Catalog.Current.Programs.Single(p => p.DisplayName == "Steam"));
        Assert.True(_rig.Inspector.RemoveCommand.CanExecute(null));
    }

    [Fact]
    public async Task F061_AC20_NotConfirmed_Finish_RemovesNothing_AC04_Question()
    {
        var flow = await _rig.DiscordAndSteam(removesEntry: false).StartFlowAsync("Discord");

        var question = await _rig.DialogAsync<UninstallerQuestionViewModel>();
        Assert.Equal(["Проверить снова", "Искать остатки", "Завершить"], question.Buttons.Select(b => b.Label));
        Assert.Null(question.DefaultButton);
        question.CancelCommand.Execute(null); // Esc = "Finish"
        await SummaryAsync(flow);

        Assert.Equal(0, _rig.Scanner.Calls);
        Assert.Equal("Удаление прервано", flow.Summary!.Title);
        Assert.Equal("Остатки не удалялись", flow.Summary.NoRemovalText);
        Assert.True(Exists(UninstallRig.DiscordData));
        Assert.True(UserKeyExists());
        await _rig.Catalog.LoadAsync(UninstallRig.Ct);
        Assert.Contains(_rig.Catalog.Current.Programs, p => p.DisplayName == "Discord");
    }

    [Fact]
    public async Task F061_AC04_ErrorCode_SearchButtonStartsTheSearch()
    {
        _rig.DiscordAndSteam(removesEntry: false);
        _rig.Runner.OnRun = (_, _) => 1603;
        var flow = await _rig.StartFlowAsync("Discord");

        var question = await _rig.DialogAsync<UninstallerQuestionViewModel>();
        Assert.Contains("ошибкой", question.Message, StringComparison.Ordinal);
        Assert.Contains("1603", question.Message, StringComparison.Ordinal);
        UninstallRig.Click(question, 1);
        await _rig.UntilAsync(() => flow.IsSelection);

        Assert.Equal(1, _rig.Scanner.Calls);
    }

    [Fact]
    public async Task F061_AC03_WaitingTimeAndStopWaiting()
    {
        _rig.DiscordAndSteam();
        _rig.Runner.Hold = true;
        var flow = await _rig.StartFlowAsync("Discord");
        await _rig.Runner.Waiting.WaitAsync(TimeSpan.FromSeconds(10), UninstallRig.Ct);
        await _rig.UntilAsync(() => flow.IsUninstaller);

        ((IProgress<WorkflowEvent>)flow).Report(new UninstallerWaiting(TimeSpan.FromSeconds(75)));
        _rig.Ui.RunAll();
        Assert.Equal("01:15", flow.ElapsedText);

        flow.StopWaitingCommand.Execute(null);
        Assert.False(flow.StopWaitingCommand.CanExecute(null));
        var question = await _rig.DialogAsync<UninstallerQuestionViewModel>();
        Assert.Contains("может ещё работать", question.Message, StringComparison.Ordinal);
        UninstallRig.Click(question, 2);
        await SummaryAsync(flow);
        Assert.Equal(1, _rig.Runner.Alive);
    }

    [Fact]
    public async Task F061_FR4_HintFollowsTheUninstallerWindow()
    {
        _rig.DiscordAndSteam();
        _rig.Runner.Hold = true;
        var flow = await _rig.StartFlowAsync("Discord");
        await _rig.Runner.Waiting.WaitAsync(TimeSpan.FromSeconds(10), UninstallRig.Ct);
        await _rig.UntilAsync(() => flow.IsUninstaller);

        const string inWindow = "в окне деинсталлятора";
        const string background = "работает в фоне";
        Assert.Contains(inWindow, HintAt(0, false), StringComparison.Ordinal);
        Assert.Contains(inWindow, HintAt(2, false), StringComparison.Ordinal);
        Assert.Contains(background, HintAt(3, false), StringComparison.Ordinal);
        Assert.Contains(inWindow, HintAt(4, true), StringComparison.Ordinal);
        Assert.Contains(inWindow, HintAt(5, false), StringComparison.Ordinal);
        Assert.Contains(background, HintAt(8, false), StringComparison.Ordinal);
        Assert.Contains(inWindow, HintAt(9, null), StringComparison.Ordinal);
        Assert.Contains("в открывшемся лаунчере", HintAt(10, null, byHand: true), StringComparison.Ordinal);

        flow.StopWaitingCommand.Execute(null);
        UninstallRig.Click(await _rig.DialogAsync<UninstallerQuestionViewModel>(), 2);
        await SummaryAsync(flow);

        string HintAt(int seconds, bool? hasWindow, bool byHand = false)
        {
            ((IProgress<WorkflowEvent>)flow).Report(new UninstallerWaiting(TimeSpan.FromSeconds(seconds), hasWindow, byHand));
            _rig.Ui.RunAll();
            return flow.WaitingHint;
        }
    }

    [Fact]
    public async Task F061_AC05_CancelSearch()
    {
        _rig.DiscordAndSteam();
        _rig.Scanner.Gate = new TaskCompletionSource();
        var flow = await _rig.StartFlowAsync("Discord");
        await _rig.UntilAsync(() => flow.IsScan && _rig.Scanner.Calls == 1);

        ((IProgress<WorkflowEvent>)flow).Report(new ScanProgressed(new ScanProgress(8, 3, ScanStage.Providers, 0)));
        _rig.Ui.RunAll();
        Assert.Equal("Проверено типов: 3 из 8", flow.ScanText);

        flow.CancelScanCommand.Execute(null);
        await SummaryAsync(flow);

        Assert.Equal("Поиск отменён", flow.Summary!.ScanText);
        Assert.Equal("Остатки не удалялись", flow.Summary.NoRemovalText);
    }

    [Fact]
    public async Task F061_AC07_StopBetweenItems()
    {
        var flow = await ResultsAsync();
        _rig.ItemGate = new TaskCompletionSource();
        flow.Results!.RemoveCommand.Execute(null);
        await _rig.UntilAsync(() => flow.StopRemovalCommand.CanExecute(null) && _rig.ItemsStarted == 1);

        flow.StopRemovalCommand.Execute(null);

        Assert.False(flow.StopRemovalCommand.CanExecute(null));
        Assert.Equal("Остановка после текущего элемента…", flow.RemovalHint);
        _rig.ItemGate.SetResult();
        await SummaryAsync(flow);
        Assert.Contains(flow.Summary!.Metrics, m => m is { Label: "Не выполнено", Value: "1" });
        Assert.Equal(1, _rig.ItemsStarted);
        Assert.Equal("Удаление прервано", flow.Summary.Title);
    }

    // The end the real session reports for "search anyway", with the leftovers removed and kept.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task F061_AC24_SearchAfterUnconfirmed_TitleSaysItMayBeInstalled(bool remove)
    {
        _rig.DiscordAndSteam(removesEntry: false);
        var flow = await _rig.StartFlowAsync("Discord");
        UninstallRig.Click(await _rig.DialogAsync<UninstallerQuestionViewModel>(), 1);
        await _rig.UntilAsync(() => flow.IsSelection);

        (remove ? flow.Results!.RemoveCommand : flow.Results!.DeclineCommand).Execute(null);
        await SummaryAsync(flow);

        Assert.Equal("Удаление Discord не подтверждено — программа может быть ещё установлена", flow.Summary!.Title);
    }

    [Fact]
    public async Task F061_CloseRightAfterRemove_IsAlreadyClosingDuringRemoval()
    {
        var flow = await ResultsAsync();
        _rig.ItemGate = new TaskCompletionSource();
        flow.Results!.RemoveCommand.Execute(null);

        // Before any event of the session has reached the screen.
        var close = _rig.Coordinator.ConfirmCloseAsync();
        Assert.False(flow.StopRemovalCommand.CanExecute(null)); // the step has not started: a stop would be lost
        var dialog = await _rig.DialogAsync<CloseDuringUninstallViewModel>();
        Assert.Equal("Остановить и закрыть", dialog.Buttons[1].Label);
        UninstallRig.Click(dialog, 1);
        _rig.ItemGate.SetResult();
        await _rig.UntilAsync(() => close.IsCompleted && flow.IsSummary);

        Assert.True(await close);
        Assert.InRange(_rig.ItemsStarted, 0, 1);
        Assert.Equal("Cancelled", _rig.Journal.Entries[^1].Data["end"]);
    }

    [Fact]
    public async Task F061_AC12_StepError_NoExceptionText()
    {
        _rig.DiscordAndSteam();
        _rig.Scanner.Failure = new InvalidOperationException("secret trace");
        var flow = await _rig.StartFlowAsync("Discord");
        await SummaryAsync(flow);

        Assert.Equal(StepState.Failed, flow.Steps.Single(s => s.Id == "scan").State);
        Assert.Equal("Ошибка поиска остатков", flow.Summary!.FailureText);
    }

    [Fact]
    public async Task F061_AC14_CloseWhileWaiting()
    {
        _rig.DiscordAndSteam();
        _rig.Runner.Hold = true;
        var flow = await _rig.StartFlowAsync("Discord");
        await _rig.Runner.Waiting.WaitAsync(TimeSpan.FromSeconds(10), UninstallRig.Ct);
        Assert.True(_rig.Coordinator.NeedsConfirmation);

        var stay = _rig.Coordinator.ConfirmCloseAsync();
        var dialog = await _rig.DialogAsync<CloseDuringUninstallViewModel>();
        Assert.Same(dialog.Buttons[0], dialog.DefaultButton);
        dialog.CancelCommand.Execute(null);
        Assert.False(await stay);
        Assert.False(flow.IsSummary);

        await _rig.UntilAsync(() => _rig.Host.Current is null);
        var close = _rig.Coordinator.ConfirmCloseAsync();
        UninstallRig.Click(await _rig.DialogAsync<CloseDuringUninstallViewModel>(), 1);
        await _rig.UntilAsync(() => close.IsCompleted);

        Assert.True(await close);
        Assert.Equal(1, _rig.Runner.Alive);
        Assert.Equal("Cancelled", _rig.Journal.Entries[^1].Data["end"]);
    }

    [Fact]
    public async Task F061_AC15_16_CloseDuringRemoval_WaitsForTheCurrentItem()
    {
        var flow = await ResultsAsync();
        _rig.ItemGate = new TaskCompletionSource();
        flow.Results!.RemoveCommand.Execute(null);
        await _rig.UntilAsync(() => flow.StopRemovalCommand.CanExecute(null) && _rig.ItemsStarted == 1);

        var close = _rig.Coordinator.ConfirmCloseAsync();
        var dialog = await _rig.DialogAsync<CloseDuringUninstallViewModel>();
        Assert.Equal("Остановить и закрыть", dialog.Buttons[1].Label);
        UninstallRig.Click(dialog, 1);
        await Task.Delay(100, UninstallRig.Ct);
        _rig.Ui.RunAll();
        Assert.False(close.IsCompleted);

        _rig.ItemGate.SetResult();
        await _rig.UntilAsync(() => close.IsCompleted && flow.IsSummary);

        Assert.True(await close);
        Assert.Equal(1, _rig.ItemsStarted);
        Assert.Equal(JournalActionKind.WorkflowFinished, _rig.Journal.Entries[^1].Kind);
        Assert.Equal("Cancelled", _rig.Journal.Entries[^1].Data["end"]);
        Assert.False(_rig.Coordinator.NeedsConfirmation); // the summary closes without a question
    }
}
