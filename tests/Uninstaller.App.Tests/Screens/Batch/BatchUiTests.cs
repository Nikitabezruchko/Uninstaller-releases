using Microsoft.Extensions.Logging.Abstractions;
using Uninstaller.App.Dialogs;
using Uninstaller.Core.Settings;
using Uninstaller.App.Screens.Batch;
using Uninstaller.App.Screens.Programs;
using Uninstaller.App.Screens.Uninstall;
using Uninstaller.App.Shell;
using Uninstaller.App.Tests.Screens.Uninstall;
using Uninstaller.App.Tests.Screens.Quarantine;
using Uninstaller.App.Tests.Ui;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing.Fakes;
using static Uninstaller.App.Tests.Screens.Programs.ProgramTestData;

namespace Uninstaller.App.Tests.Screens.Batch;

/// <summary>F-076 (P-62): the multi-select mode, the confirmation, the queue screen and the summary through the ViewModels (S-17: fakes only).</summary>
public sealed class BatchUiTests : IDisposable
{
    private readonly UninstallRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private void TwoPrograms()
    {
        _rig.Add("alpha", "Alpha", @"C:\Alpha", @"""C:\Alpha\unins.exe""").Add("beta", "Beta", @"C:\Beta", @"""C:\Beta\unins.exe""");
        foreach (var file in new[] { @"C:\Alpha\unins.exe", @"C:\Alpha\a.dat", @"C:\Beta\unins.exe", @"C:\Beta\b.dat" })
        {
            _rig.Files.AddFile(file, "x");
        }

        _rig.Runner.OnRun = (exe, _) =>
        {
            var (key, dir) = exe.Contains("Alpha", StringComparison.Ordinal) ? ("alpha", @"C:\Alpha") : ("beta", @"C:\Beta");
            _rig.Registry.DeleteKeyTree(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{UninstallKeyBuilder.MachineRoot}\{key}");
            _rig.DeleteTree(dir);
            return 0;
        };
    }

    private async Task CheckBothAsync(params string[] names)
    {
        names = names.Length == 0 ? ["Alpha", "Beta"] : names;
        await _rig.Catalog.LoadAsync(UninstallRig.Ct);
        _rig.Checks.SetMode(true);
        foreach (var p in _rig.Catalog.Current.Programs.Where(p => names.Contains(p.DisplayName)))
        {
            Assert.Null(_rig.Checks.SetChecked(p, true));
        }

        _rig.Checks.ListOrder = () => [.. _rig.Catalog.Current.Programs];
    }

    // F-076 AC-1 (FR-1, FR-2) in the mode of the list
    [Fact]
    public void AC1_ModeChecksRefusalsAndVisibleOnlyCtrlA()
    {
        var l = Localizer(AppLanguage.En);
        var checks = new BatchChecks(l);
        var all = Enumerable.Range(0, 25).Select(i => P("p" + i, "P" + i, traits: i == 3 ? ProgramTraits.NoLeftoverSearch : ProgramTraits.None)).ToList();
        var rows = all.Select(p => new ProgramRowViewModel(p, l, checks)).ToList();

        Assert.False(rows[0].IsCheckVisible);
        Assert.Null(checks.SetChecked(all[0], true)); // outside the mode nothing is checked
        Assert.False(checks.IsChecked(all[0].Id));

        checks.SetMode(true);
        Assert.True(rows[0].IsCheckVisible);
        Assert.False(rows[3].CanCheck);
        Assert.Equal(l["Batch.Refusal.SystemComponent"], rows[3].CheckTip);
        rows[3].IsChecked = true;
        Assert.False(checks.IsChecked(all[3].Id));

        Assert.Equal(20, checks.SelectVisible(all));
        Assert.False(checks.IsChecked(all[3].Id));
        Assert.Equal(l.Format("Batch.Refusal.LimitReached", 20), checks.SetChecked(all[24], true));
        Assert.Equal(20, checks.Count);

        checks.SetMode(false); // leaving the mode drops every check
        Assert.Equal(0, checks.Count);
        checks.SetMode(true);
        Assert.Equal(9, checks.SelectVisible(all.Take(10))); // only the rows that are visible; the system component is left out
        Assert.Equal(9, checks.Count);
    }

    [Fact]
    public void AC1_BusyBlocksChecks_AndTheQueueFollowsTheListOrder()
    {
        var l = Localizer(AppLanguage.En);
        var checks = new BatchChecks(l);
        var all = Enumerable.Range(0, 5).Select(i => P("p" + i, "P" + i)).ToList();
        checks.SetMode(true);
        checks.IsBusy = () => true;
        Assert.Equal(l["Batch.Refusal.Busy"], checks.SetChecked(all[0], true));
        checks.IsBusy = () => false;
        checks.SetChecked(all[4], true);
        checks.SetChecked(all[1], true);
        checks.ListOrder = () => all;
        Assert.Equal(["p1", "p4"], checks.BuildQueue().Select(p => p.Id.Value));
    }

    // F-076 AC-2 (FR-3): Cancel in the common confirmation starts nothing
    [Fact]
    public async Task AC2_CancelInTheConfirmationStartsNothing()
    {
        TwoPrograms();
        await CheckBothAsync();
        var start = _rig.BatchCoordinator.StartAsync();
        var dialog = await _rig.DialogAsync<BatchConfirmViewModel>();
        await _rig.UntilAsync(() => !dialog.Content.IsChecking);
        Assert.Equal(2, dialog.Content.Items.Count);
        Assert.Same(dialog.Buttons[0], dialog.DefaultButton); // the start focus is on Cancel
        dialog.CancelCommand.Execute(null);
        await start;

        Assert.Null(_rig.BatchCoordinator.Flow);
        Assert.Empty(_rig.Runner.Calls);
        Assert.Empty(_rig.Journal.Entries);
        Assert.Same(_rig.Programs, _rig.Navigation.CurrentScreen);
    }

    // F-076 AC-3, AC-4, AC-11, AC-12 end to end through the screen
    [Fact]
    public async Task EndToEnd_TwoPrograms_OneByOne_OneListOfLeftovers_OneSummary()
    {
        TwoPrograms();
        await CheckBothAsync();
        Assert.IsType<BatchSelectionPanel>(_rig.Shell.InspectorContent);
        var start = _rig.BatchCoordinator.StartAsync();
        var dialog = await _rig.DialogAsync<BatchConfirmViewModel>();
        await _rig.UntilAsync(() => !dialog.Content.IsChecking);
        UninstallRig.Click(dialog, 1);
        await start;

        var flow = _rig.BatchCoordinator.Flow!;
        Assert.Same(flow, _rig.Navigation.CurrentScreen);
        Assert.IsType<BatchFlowPanel>(_rig.Shell.InspectorContent);
        Assert.False(_rig.Shell.IsSidebarEnabled);
        Assert.True(_rig.BatchCoordinator.NeedsConfirmation);

        var order = new List<string>();
        flow.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(flow.Current) && flow.Current is { } shown)
            {
                order.Add(shown.ProgramName);
            }
        };
        await _rig.UntilAsync(() =>
        {
            if (flow.Current is { } current)
            {
                if (current.IsSelection && current.Results is { } results)
                {
                    // The user's choice: nothing found is declined, otherwise the default selection is removed.
                    if (results.RemoveCommand.CanExecute(null))
                    {
                        results.RemoveCommand.Execute(null);
                    }
                    else
                    {
                        results.DeclineCommand.Execute(null);
                    }
                }
            }

            return flow.IsSummary;
        });

        Assert.Equal(["Alpha", "Beta", _rig.L.Format("Batch.Leftovers.Programs", 2)], order);
        Assert.Equal(2, _rig.Runner.Calls.Count);
        Assert.Equal([BatchItemStatus.Removed, BatchItemStatus.Removed], flow.Queue.Select(q => q.Status));
        Assert.Equal(["Alpha", "Beta"], flow.Summary!.Rows.Select(r => r.Name));
        Assert.Contains("2", flow.Summary.TotalsText);
        Assert.Equal(_rig.L["Batch.Summary.Title.Completed"], flow.Summary.Title);
        var kinds = _rig.Journal.Entries.Select(e => e.Kind).Where(k => k is JournalActionKind.BatchStarted or JournalActionKind.BatchFinished
            or JournalActionKind.WorkflowStarted or JournalActionKind.WorkflowFinished).ToList();
        Assert.Equal(
            [JournalActionKind.BatchStarted, JournalActionKind.WorkflowStarted, JournalActionKind.WorkflowFinished,
                JournalActionKind.WorkflowStarted, JournalActionKind.WorkflowFinished, JournalActionKind.BatchFinished], kinds);
        Assert.False(_rig.BatchCoordinator.NeedsConfirmation);

        flow.DoneCommand.Execute(null);
        Assert.Same(_rig.Programs, _rig.Navigation.CurrentScreen);
        Assert.Equal(1, _rig.Programs.Refreshes);
        Assert.True(_rig.Shell.IsSidebarEnabled);
        Assert.Same(_rig.Inspector, _rig.Shell.InspectorContent);
        Assert.Equal(0, _rig.Checks.Count);
        Assert.Null(_rig.BatchCoordinator.Flow);
    }

    /// <summary>Starts the batch of the checked programs and drives it: at the common list <paramref name="atSelection"/> sees the rows and may
    /// change the marks, then what is marked is removed (the user's plain "Remove").</summary>
    private async Task<BatchFlowViewModel> RunBatchAsync(Action<LeftoverResultsViewModel> atSelection)
    {
        var start = _rig.BatchCoordinator.StartAsync();
        var dialog = await _rig.DialogAsync<BatchConfirmViewModel>();
        await _rig.UntilAsync(() => !dialog.Content.IsChecking);
        UninstallRig.Click(dialog, 1);
        await start;
        var flow = _rig.BatchCoordinator.Flow!;
        var handled = new HashSet<LeftoverResultsViewModel>();
        await _rig.UntilAsync(() =>
        {
            if (flow.Current is { IsSelection: true, Results: { } results } && handled.Add(results))
            {
                atSelection(results);
                if (results.RemoveCommand.CanExecute(null))
                {
                    results.RemoveCommand.Execute(null);
                }
                else
                {
                    results.DeclineCommand.Execute(null);
                }
            }

            return flow.IsSummary;
        });
        return flow;
    }

    /// <summary>Beta lives inside the folder of Alpha; both uninstallers leave a file behind.</summary>
    private void Nested(int betaExitCode = 0)
    {
        _rig.Add("alpha", "Alpha", @"C:\Alpha", @"""C:\Alpha\unins.exe""").Add("beta", "Beta", @"C:\Alpha\Beta", @"""C:\Alpha\Beta\unins.exe""");
        foreach (var file in new[] { @"C:\Alpha\unins.exe", @"C:\Alpha\a.dat", @"C:\Alpha\Beta\unins.exe", @"C:\Alpha\Beta\beta.dll" })
        {
            _rig.Files.AddFile(file, "x");
        }

        _rig.Runner.OnRun = (exe, _) =>
        {
            var beta = exe.Contains(@"Alpha\Beta", StringComparison.Ordinal);
            if (beta && betaExitCode != 0)
            {
                return betaExitCode;
            }

            _rig.Registry.DeleteKeyTree(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{UninstallKeyBuilder.MachineRoot}\{(beta ? "beta" : "alpha")}");
            _rig.Files.DeleteFile(beta ? @"C:\Alpha\Beta\unins.exe" : @"C:\Alpha\unins.exe");
            return 0;
        };
    }

    // F-076 AC-5: one list by programs; what is not marked stays, even inside the marked folder of another program
    [Fact]
    public async Task AC5_OneListByProgram_AndAnUnmarkedLeftoverInsideAnotherProgramsFolderStays()
    {
        Nested();
        await CheckBothAsync();
        var lists = 0;
        var flow = await RunBatchAsync(results =>
        {
            lists++;
            Assert.Equal(["Alpha", "Beta"], results.Items.OfType<ResultSectionItem>().Select(i => i.Title));
            Assert.All(results.Rows, r => Assert.Equal(
                r.Name.Contains(@"\Beta", StringComparison.OrdinalIgnoreCase) || r.Name.EndsWith(@"\beta", StringComparison.OrdinalIgnoreCase),
                r.Finding.Owner.Anchors.DisplayName == "Beta"));
            Assert.Equal(results.Rows.Count, results.Rows.Select(r => r.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.Contains(results.Rows, r => r.IsChecked && r.Name == @"C:\Alpha");
            foreach (var row in results.Rows.Where(r => r.IsChecked && r.Finding.Owner.Anchors.DisplayName == "Beta").ToList())
            {
                results.ToggleCommand.Execute(row);
            }
        });

        Assert.Equal(1, lists);
        Assert.False(_rig.Files.Exists(@"C:\Alpha\a.dat"));
        Assert.True(_rig.Files.Exists(@"C:\Alpha\Beta\beta.dll"));
        Assert.Equal([BatchItemStatus.Removed, BatchItemStatus.Removed], flow.Queue.Select(q => q.Status));
        Assert.NotEqual(_rig.L["Batch.Row.NoLeftovers"], flow.Summary!.Rows[0].Details);
        Assert.Equal(_rig.L["Batch.Row.NoLeftovers"], flow.Summary.Rows[1].Details);
    }

    // F-076 AC-5: everything marked - both programs go, each with its own quarantine record
    [Fact]
    public async Task AC5_EverythingMarked_BothProgramsAreCleaned()
    {
        Nested();
        await CheckBothAsync();
        await RunBatchAsync(_ => { });

        Assert.False(_rig.Files.Exists(@"C:\Alpha\a.dat"));
        Assert.False(_rig.Files.Exists(@"C:\Alpha\Beta\beta.dll"));
        var records = _rig.Journal.Entries.Where(e => e.Kind == JournalActionKind.RemovalStarted).ToList();
        Assert.Equal(["Alpha", "Beta"], records.Select(e => e.Program!.Name).Order(StringComparer.Ordinal));
        Assert.Equal(2, records.Select(e => e.OperationId).Distinct().Count());
    }

    // F-076 AC-5, FR-6 (S-05/S-06): Beta is not removed, so nothing of it is offered or touched
    [Fact]
    public async Task AC5_AProgramThatFailedToUninstall_IsProtectedInsideTheFolderOfTheRemovedOne()
    {
        Nested(betaExitCode: 1603);
        await CheckBothAsync();
        var start = _rig.BatchCoordinator.StartAsync();
        var dialog = await _rig.DialogAsync<BatchConfirmViewModel>();
        await _rig.UntilAsync(() => !dialog.Content.IsChecking);
        UninstallRig.Click(dialog, 1);
        await start;
        var flow = _rig.BatchCoordinator.Flow!;
        var question = await _rig.DialogAsync<UninstallerQuestionViewModel>();
        Assert.Equal(2, question.Buttons.Count); // no "search leftovers" in a batch: the removal is not confirmed
        UninstallRig.Click(question, 1);
        await _rig.UntilAsync(() => flow.Current is { IsSelection: true } || flow.IsSummary);
        Assert.False(flow.IsSummary, flow.Summary?.FailureText + string.Join("|", flow.Summary?.Rows.Select(r => r.StatusText + ":" + r.Details) ?? []));
        var results = flow.Current!.Results!;

        Assert.DoesNotContain(results.Rows, r => r.IsSelectable && r.Name.Contains(@"\Beta", StringComparison.OrdinalIgnoreCase));
        var folder = Assert.Single(results.Rows, r => r.Name == @"C:\Alpha");
        Assert.False(folder.IsChecked); // a folder with another program inside is never marked by default
        results.ToggleCommand.Execute(folder);
        results.RemoveCommand.Execute(null);
        await _rig.UntilAsync(() => flow.IsSummary);

        Assert.False(_rig.Files.Exists(@"C:\Alpha\a.dat"));
        Assert.True(_rig.Files.Exists(@"C:\Alpha\Beta\beta.dll"));
        Assert.True(_rig.Files.Exists(@"C:\Alpha\Beta\unins.exe"));
        Assert.Equal([BatchItemStatus.Removed, BatchItemStatus.Failed], flow.Queue.Select(q => q.Status));
        Assert.Contains(_rig.L["Batch.Row.NotSearched"], flow.Summary!.Rows[1].Details, StringComparison.Ordinal);
    }

    // F-076 FR-6 (safety S2-1): Beta is registered as a part of Alpha (ParentKeyName), so Alpha's anchors hold Beta's folder.
    [Theory]
    [InlineData(1603, false)]
    [InlineData(0, true)]
    public async Task FR6_APartOfTheRemovedProgramThatIsStillInstalled_IsNeverOffered(int betaExitCode, bool searched)
    {
        TwoPrograms();
        _rig.Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{UninstallKeyBuilder.MachineRoot}\beta", "ParentKeyName", RegistryValue.String("alpha"));
        _rig.Runner.OnRun = (exe, _) =>
        {
            var beta = exe.Contains("Beta", StringComparison.Ordinal);
            if (beta && betaExitCode != 0)
            {
                return betaExitCode;
            }

            _rig.Registry.DeleteKeyTree(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{UninstallKeyBuilder.MachineRoot}\{(beta ? "beta" : "alpha")}");
            _rig.Files.DeleteFile(beta ? @"C:\Beta\unins.exe" : @"C:\Alpha\unins.exe");
            return 0;
        };
        await CheckBothAsync();
        var start = _rig.BatchCoordinator.StartAsync();
        var dialog = await _rig.DialogAsync<BatchConfirmViewModel>();
        await _rig.UntilAsync(() => !dialog.Content.IsChecking);
        UninstallRig.Click(dialog, 1);
        await start;
        var flow = _rig.BatchCoordinator.Flow!;
        if (betaExitCode != 0)
        {
            UninstallRig.Click(await _rig.DialogAsync<UninstallerQuestionViewModel>(), 1);
        }

        await _rig.UntilAsync(() => flow.IsSummary || flow.Current is { IsSelection: true });
        Assert.Equal(searched, !flow.IsSummary);
        if (searched)
        {
            Assert.Contains(flow.Current!.Results!.Rows, r => r.Name == @"C:\Beta"); // the set-up is real: both are gone, so it is offered
            flow.Current.Results.DeclineCommand.Execute(null);
            await _rig.UntilAsync(() => flow.IsSummary);
        }
        else
        {
            Assert.Equal(0, _rig.Scanner.Calls);
            Assert.Equal(_rig.L["Batch.Row.StillInstalled"], flow.Summary!.Rows[0].Details);
        }

        Assert.True(_rig.Files.Exists(@"C:\Beta\b.dat"));
    }

    // F-076 AC-13 (negative): Discord and a Steam game of one queue: the game's Discord library is the game's leftover, never Discord's
    [Fact]
    public async Task AC13_DiscordAndASteamGameInOneQueue_TheGamesDiscordLibraryBelongsToTheGame()
    {
        _rig.DiscordAndSteam();
        _rig.Runner.OnRun = (exe, _) =>
        {
            if (exe.Contains("Update.exe", StringComparison.Ordinal))
            {
                _rig.Registry.DeleteKeyTree(RegistryHive.CurrentUser, RegistryView.Registry64, $@"{UninstallKeyBuilder.UserRoot}\Discord");
                _rig.DeleteTree(UninstallRig.Discord);
            }
            else
            {
                _rig.Registry.DeleteKeyTree(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{UninstallKeyBuilder.MachineRoot}\Steam App 100");
                _rig.Files.DeleteFile(UninstallRig.Game + @"\game.exe");
            }

            return 0;
        };
        await CheckBothAsync("Discord", "Some Game");
        var flow = await RunBatchAsync(results =>
        {
            Assert.Contains(results.Rows, r => r.Name.StartsWith(UninstallRig.Game, StringComparison.OrdinalIgnoreCase));
            Assert.All(results.Rows.Where(r => r.Name.StartsWith(UninstallRig.Steam, StringComparison.OrdinalIgnoreCase)),
                r => Assert.Equal("Some Game", r.Finding.Owner.Anchors.DisplayName));
            foreach (var row in results.Rows.Where(r => r.IsChecked && r.Finding.Owner.Anchors.DisplayName == "Some Game").ToList())
            {
                results.ToggleCommand.Execute(row);
            }
        });

        Assert.True(_rig.Files.Exists(UninstallRig.Game + @"\discord-rpc.dll")); // Discord's cleanup did not take it
        Assert.False(_rig.Files.Exists(UninstallRig.DiscordData + @"\settings.json"));
        Assert.True(_rig.Files.Exists(UninstallRig.Steam + @"\steam.exe")); // Steam itself was not in the queue
        Assert.Equal(["Discord", "Some Game"], flow.Queue.Select(q => q.Name));
    }

    // F-076 AC-10 (FR-9): "Stop the batch" while an uninstaller runs, then again during the common search
    [Fact]
    public async Task AC10_StopIsAvailableAgainForTheLeftovers_AndRemovesNothing()
    {
        TwoPrograms();
        _rig.Scanner.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await CheckBothAsync();
        var start = _rig.BatchCoordinator.StartAsync();
        var dialog = await _rig.DialogAsync<BatchConfirmViewModel>();
        await _rig.UntilAsync(() => !dialog.Content.IsChecking);
        var uninstall = _rig.Runner.OnRun!;
        _rig.Runner.OnRun = (exe, args) =>
        {
            if (exe.Contains("Beta", StringComparison.Ordinal))
            {
                _rig.BatchCoordinator.Flow!.StopBatchCommand.Execute(null);
            }

            return uninstall(exe, args);
        };
        UninstallRig.Click(dialog, 1);
        await start;
        var flow = _rig.BatchCoordinator.Flow!;

        await _rig.UntilAsync(() => _rig.Scanner.Calls == 1 && flow.StopBatchCommand.CanExecute(null)); // Alpha is removed: its leftovers are offered
        Assert.Equal(BatchItemStatus.Removed, flow.Queue[0].Status);
        flow.StopBatchCommand.Execute(null);
        Assert.False(flow.StopBatchCommand.CanExecute(null));
        await _rig.UntilAsync(() => flow.IsSummary);

        Assert.Equal(_rig.L["Batch.Summary.Title.Stopped"], flow.Summary!.Title);
        Assert.DoesNotContain(_rig.Journal.Entries, e => e.Kind == JournalActionKind.RemovalStarted);
        Assert.IsNotType<BatchContinueViewModel>(_rig.Host.Current); // no question after a stop of the user
        Assert.Equal("Stopped", _rig.Journal.Entries[^1].Data["end"]);
    }

    // F-076 FR-9, F-061 FR-11: closing the window during the batch goes through the abort of the run
    [Fact]
    public async Task ClosingTheWindow_AbortsTheRun_AndNoLeftoversAreRemoved()
    {
        TwoPrograms();
        _rig.Scanner.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await CheckBothAsync();
        var start = _rig.BatchCoordinator.StartAsync();
        var dialog = await _rig.DialogAsync<BatchConfirmViewModel>();
        await _rig.UntilAsync(() => !dialog.Content.IsChecking);
        UninstallRig.Click(dialog, 1);
        await start;
        var flow = _rig.BatchCoordinator.Flow!;
        await _rig.UntilAsync(() => _rig.Scanner.Calls == 1);

        var close = ((IWindowCloseGuard)_rig.BatchCoordinator).ConfirmCloseAsync();
        var question = await _rig.DialogAsync<CloseDuringUninstallViewModel>();
        UninstallRig.Click(question, 1);
        Assert.True(await close);
        await _rig.UntilAsync(() => flow.IsSummary);

        Assert.DoesNotContain(_rig.Journal.Entries, e => e.Kind == JournalActionKind.RemovalStarted);
        Assert.Equal([BatchItemStatus.Removed, BatchItemStatus.Removed], flow.Queue.Select(q => q.Status));
        Assert.Equal("Cancelled", _rig.Journal.Entries[^1].Data["end"]);
    }

    // F-076 FR-8: the question after a failure; every way out but "Continue" is "Stop"
    [Theory]
    [InlineData(1, BatchContinueAnswer.Continue)]
    [InlineData(0, BatchContinueAnswer.Stop)]
    public async Task FR8_ContinueQuestion_DefaultsToStop(int button, BatchContinueAnswer expected)
    {
        var dialogs = new FakeDialogs { Answer = d => d.Buttons[button] };
        IBatchHost host = NewFlow(dialogs);
        var answer = await host.AskContinueAsync(new BatchFailure(P("a", "A"), BatchItemStatus.Failed, null), UninstallRig.Ct);
        Assert.Equal(expected, answer);
        var shown = Assert.IsType<BatchContinueViewModel>(Assert.Single(dialogs.Shown));
        Assert.Same(shown.Buttons[0], shown.DefaultButton);
        Assert.Contains("A", shown.Message);
    }

    [Fact]
    public async Task FR8_ClosedContinueQuestion_IsStop()
    {
        var dialogs = new FakeDialogs { Answer = _ => null };
        IBatchHost host = NewFlow(dialogs);
        Assert.Equal(BatchContinueAnswer.Stop, await host.AskContinueAsync(new BatchFailure(P("a", "A"), BatchItemStatus.Cancelled, null), UninstallRig.Ct));
    }

    private BatchFlowViewModel NewFlow(IDialogService dialogs)
    {
        var l = Localizer(AppLanguage.En);
        return new BatchFlowViewModel([P("a", "A")], p => throw new InvalidOperationException(), _ => { }, dialogs, new ImmediateDispatcher(), l,
            NullLogger.Instance);
    }
}
