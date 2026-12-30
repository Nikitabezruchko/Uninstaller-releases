using System.Diagnostics;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.App.Services;
using Uninstaller.App.Shell;
using Uninstaller.Core.Launchers;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Reports;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.App.Screens.Uninstall;

public enum FlowStage
{
    /// <summary>Preparation and pluggable steps.</summary>
    Working,
    Uninstaller,
    Scan,
    Selection,
    Removal,
    Summary,
}

/// <summary>A line of the step list of the right panel.</summary>
public sealed partial class FlowStepItem(string id, string name) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVisible))]
    private StepState _state = StepState.Pending;

    /// <summary>The user pressed "Skip": the step applied, so it stays in the list.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVisible))]
    private bool _skippedByUser;

    public bool IsVisible => (State != StepState.Skipped || SkippedByUser)
        && (Id != LibraryGamesRemovalStep.StepId || State != StepState.Pending);

    [ObservableProperty]
    private string _stateText = string.Empty;

    public string Id { get; } = id;

    public string Name { get; } = name;
}

/// <summary>The content of the right panel while the flow is on screen.</summary>
public sealed record UninstallFlowPanel(UninstallFlowViewModel Flow);

/// <summary>
/// F-061: one uninstalling run on screen. The session runs on the pool; its events and results come to the UI thread
/// through the dispatcher. The screen decides nothing about what is removed: the selection is the one of the results screen.
/// </summary>
public sealed partial class UninstallFlowViewModel : ScreenViewModel, IBatchLeftoversUi
{
    private static readonly TimeSpan NoWindowDelay = TimeSpan.FromSeconds(3);

    private readonly InstalledProgram _program;
    private readonly CatalogSnapshot _snapshot;
    private readonly bool _showLowConfidence;
    private readonly bool _useFileQuarantine;
    private readonly bool _showOtherPrograms;
    private readonly IDialogService _dialogs;
    private readonly IUiDispatcher _ui;
    private readonly ILocalizer _l;
    private readonly ILogger _log;
    private readonly ResultPathActions? _pathActions;
    private readonly CancellationTokenSource _abort = new();
    private UninstallSession? _session;
    private TimeSpan? _noWindowSince; // when the uninstaller was first seen without a window
    private Task _phase = Task.CompletedTask;
    private int _found;
    private bool _removalStarted; // the removal step of the session runs: only from then on "Stop" reaches it
    private AutoRemovalStarted? _autoRemoval; // F-057: the removal without a selection, after a refused uninstaller
    private IReadOnlyList<InstalledProgram>? _batchPrograms; // F-076: the common leftovers of these programs, not one program
    private Action? _batchCancelStep; // F-076: in a batch the run drives the session, so "stop waiting" etc. go through it
    private readonly long _createdAt = Stopwatch.GetTimestamp();
    private long _stageSince = Stopwatch.GetTimestamp();
    private WorkflowScan? _scan; // F-094: kept for a problem report, also when there was nothing to choose
    private UninstallSummary? _finished;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWorking), nameof(IsUninstaller), nameof(IsScan), nameof(IsSelection), nameof(IsRemoval), nameof(IsSummary))]
    private FlowStage _stage = FlowStage.Working;

    [ObservableProperty]
    private string _stageTitle = string.Empty;

    [ObservableProperty]
    private string _elapsedText = "00:00";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WaitingHint))]
    private bool _isUninstallerInBackground;

    /// <summary>F-068 FR-8: the launcher has no command for it, the user removes the game in the launcher.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WaitingHint))]
    private bool _isRemovedByHand;

    [ObservableProperty]
    private string _scanText = string.Empty;

    [ObservableProperty]
    private int _scanDone;

    [ObservableProperty]
    private int _scanTotal = 1;

    [ObservableProperty]
    private int _removalDone;

    [ObservableProperty]
    private int _removalTotal = 1;

    [ObservableProperty]
    private string _removalText = string.Empty;

    [ObservableProperty]
    private string _removalItem = string.Empty;

    /// <summary>BUG-049-01: the elements done inside the folder being removed element by element; empty otherwise.</summary>
    [ObservableProperty]
    private string _removalFilesText = string.Empty;

    [ObservableProperty]
    private string? _removalItemFull;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StopWaitingCommand))]
    private bool _canStopWaiting = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelScanCommand))]
    private bool _canCancelScan = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StopRemovalCommand))]
    private bool _isStopping;

    [ObservableProperty]
    private LeftoverResultsViewModel? _results;

    [ObservableProperty]
    private UninstallSummaryViewModel? _summary;

    public UninstallFlowViewModel(
        InstalledProgram program, CatalogSnapshot snapshot, bool showLowConfidence,
        IDialogService dialogs, IUiDispatcher ui, ILocalizer l, ILogger log,
        bool useFileQuarantine, bool showOtherPrograms = false, ResultPathActions? pathActions = null)
    {
        _useFileQuarantine = useFileQuarantine;
        _pathActions = pathActions;
        _showOtherPrograms = showOtherPrograms;
        _program = program ?? throw new ArgumentNullException(nameof(program));
        _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        _showLowConfidence = showLowConfidence;
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _l = l ?? throw new ArgumentNullException(nameof(l));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        Card = new ProgramCard(program, l);
    }

    /// <summary>"Done" on the summary.</summary>
    public event Action? Finished;

    /// <summary>BUG-077-01: set when the summary was left to go to the quarantine.</summary>
    public Screens.Quarantine.QuarantineRequest? QuarantineRequest { get; private set; }

    public ProgramCard Card { get; }

    public List<FlowStepItem> Steps { get; } = [];

    public string ProgramName => _batchPrograms is { } programs ? _l.Format("Batch.Leftovers.Programs", programs.Count) : _program.DisplayName;

    public InstalledProgram Program => _program;

    public string WaitingText => _l.Format("Flow.Waiting", _program.DisplayName);

    public string WaitingHint => _l[IsRemovedByHand ? "Flow.WaitingHintByHand"
        : IsUninstallerInBackground ? "Flow.WaitingHintBackground" : "Flow.WaitingHint"];

    public bool IsWorking => Stage == FlowStage.Working;

    public bool IsUninstaller => Stage == FlowStage.Uninstaller;

    public bool IsScan => Stage == FlowStage.Scan;

    public bool IsSelection => Stage == FlowStage.Selection;

    public bool IsRemoval => Stage == FlowStage.Removal;

    public bool IsSummary => Stage == FlowStage.Summary;

    public string RemovalHint =>
        IsStopping ? _l["Flow.Stopping"]
        : _autoRemoval is null ? _l["Flow.Removing"]
        : _autoRemoval.ExitCode is { } code ? _l.Format("Flow.AutoRemoving", code) : _l["Flow.AutoRemoving.NotStarted"];

    /// <summary>Starts the first phase. Once.</summary>
    public void Start(UninstallSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (_session is not null)
        {
            throw new InvalidOperationException("The flow is already started.");
        }

        _session = session;
        foreach (var step in session.Steps)
        {
            Steps.Add(NewStep(step.Id));
        }

        Steps.Add(NewStep("summary"));
        StageTitle = Steps[0].Name;
        _phase = RunScanAsync(session);
    }

    /// <summary>
    /// F-076 FR-4, FR-10: this flow is one program of a batch. The batch run drives the session; this screen only shows it. <paramref name="cancelStep"/> stops the current step of the CURRENT program (F-054 FR-18).
    /// </summary>
    public void EnterBatchMode(Action cancelStep) => _batchCancelStep = cancelStep ?? throw new ArgumentNullException(nameof(cancelStep));

    /// <summary>F-076 FR-5: this flow is the common search, choice and removal of <paramref name="programs"/>. Before it is shown.</summary>
    public void EnterBatchLeftovers(IReadOnlyList<InstalledProgram> programs, Action cancelStep)
    {
        _batchPrograms = programs ?? throw new ArgumentNullException(nameof(programs));
        EnterBatchMode(cancelStep);
        StageTitle = StepName(WorkflowStep.ScanId);
    }

    /// <summary>F-076 FR-5: the leftovers screen of F-059 with the default selection of the search; the user's choice goes to the run.
    /// Closing, "do not remove" and a cancelled token are "nothing is removed".</summary>
    Task<IReadOnlySet<FindingId>?> IBatchLeftoversUi.ChooseFindingsAsync(WorkflowScan scan, CancellationToken ct)
    {
        var chosen = new TaskCompletionSource<IReadOnlySet<FindingId>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ui.Post(() =>
        {
            if (ct.IsCancellationRequested)
            {
                chosen.TrySetResult(null);
                return;
            }

            _scan = scan;
            _found = scan.ShownFor(_showOtherPrograms).Length;
            if (NothingToChoose(scan))
            {
                Stage = FlowStage.Working;
                chosen.TrySetResult(null);
                return;
            }

            // The programs are gone from the catalog: the names are those taken with the anchors.
            var names = scan.All.Select(f => f.Owner.Anchors).DistinctBy(a => a.Program).ToDictionary(a => a.Program, a => a.DisplayName);
            var results = new LeftoverResultsViewModel(scan, ProgramName, id => names.TryGetValue(id, out var name) ? name : NameOf(id),
                _showLowConfidence, _l, _useFileQuarantine, _showOtherPrograms, _batchPrograms?.Select(p => p.Id).ToList(), _pathActions);
            results.RemoveRequested += selection =>
            {
                StageTitle = StepName(WorkflowStep.RemovalId);
                Stage = FlowStage.Removal;
                chosen.TrySetResult(selection);
            };
            results.DeclineRequested += () =>
            {
                StageTitle = StepName(WorkflowStep.RemovalId);
                Stage = FlowStage.Working;
                chosen.TrySetResult(null);
            };
            Results = results;
            StageTitle = StepName(WorkflowStep.SelectionId);
            Stage = FlowStage.Selection;
            var registration = ct.Register(() => _ui.Post(() =>
            {
                results.IsClosed = true;
                chosen.TrySetResult(null);
            }));
            _ = chosen.Task.ContinueWith(_ => registration.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        });
        return chosen.Task;
    }

    private void CancelStep()
    {
        if (_session is not null)
        {
            _session.CancelCurrentStep();
        }
        else
        {
            _batchCancelStep?.Invoke();
        }
    }

    private string StepName(string id) => Steps.Find(s => s.Id == id)?.Name ?? NewStep(id).Name;

    void IProgress<WorkflowEvent>.Report(WorkflowEvent value) => _ui.Post(() => Apply(value));

    async Task<TAnswer> IUninstallInteraction.AskAsync<TAnswer>(UninstallQuestion<TAnswer> question, CancellationToken ct)
    {
        if (question is ProcessesRemainingQuestion remaining)
        {
            var processPrompt = new ProcessQuestionViewModel(Card, remaining.Processes, _l, _log, remaining.Ended);
            var response = await _dialogs.ShowAsync(processPrompt, ct).ConfigureAwait(false);
            if (response?.Value == ProcessAnswer.ContinueWithoutClosing
                && Steps.FirstOrDefault(s => s.Id == CloseProcessesStep.StepId) is { } step)
            {
                step.SkippedByUser = true;
            }

            return response is null ? question.Conservative : (TAnswer)(object)response.Value;
        }

        if (question is LibraryQuestion library)
        {
            // F-069 FR-2: closing = "keep the games".
            var answer = await _dialogs.ShowAsync(new LibraryQuestionViewModel(library, _program.DisplayName, _l, _log), ct).ConfigureAwait(false);
            return answer is null ? question.Conservative : (TAnswer)(object)answer.Value;
        }

        if (question is not UninstallerResultQuestion result)
        {
            return question.Conservative; // an unknown question (F-054 FR-4)
        }

        _ui.Post(() => CanStopWaiting = false);
        var choice = await _dialogs.ShowAsync(new UninstallerQuestionViewModel(result.Result, _l, _log, canSearch: _batchCancelStep is null && !_program.Data.InstallerType.IsPackage()), ct).ConfigureAwait(false);
        return choice is null ? question.Conservative : (TAnswer)(object)choice.Value;
    }

    /// <summary>F-069 FR-3: the list of games; closing it (Esc, the cross, cancellation) keeps the games, "Back" asks the question again.</summary>
    async Task<GameChoice> IUninstallInteraction.ChooseGamesAsync(GameChoiceRequest request, CancellationToken ct)
    {
        var result = await _dialogs.ShowAsync(new GameChoiceViewModel(request.Games, _l, _log), ct).ConfigureAwait(false);
        return result?.Value ?? GameChoice.Closed;
    }

    /// <summary>F-061 FR-11: asks, stops the workflow and waits for it — the current item of a removal is finished first.</summary>
    public async Task<bool> ConfirmCloseAsync()
    {
        try
        {
            if (Stage == FlowStage.Summary)
            {
                return true;
            }

            var dialog = new CloseDuringUninstallViewModel(Stage == FlowStage.Removal, _l, _log);
            if (await _dialogs.ShowAsync(dialog) is null)
            {
                return false;
            }

            // The abort token outlives the steps, so a stop between two steps is not lost. No process is ever killed (ADR-002 p.4).
            IsStopping = true;
            Results?.IsClosed = true;
            await _abort.CancelAsync();
            await _phase;
            if (_session is { } session)
            {
                await session.DisposeAsync();
            }

            return true;
        }
        catch (Exception e)
        {
            _log.LogError(e, "Stopping the uninstall of {Program} failed.", _program.Id);
            return false;
        }
    }

    private bool CanStopWaitingNow() => CanStopWaiting;

    [RelayCommand(CanExecute = nameof(CanStopWaitingNow))]
    private void StopWaiting()
    {
        if (CanStopWaiting)
        {
            CanStopWaiting = false;
            CancelStep();
        }
    }

    private bool CanCancelScanNow() => CanCancelScan;

    [RelayCommand(CanExecute = nameof(CanCancelScanNow))]
    private void CancelScan()
    {
        if (CanCancelScan)
        {
            CanCancelScan = false;
            CancelStep();
        }
    }

    private bool CanStopRemoval() => _removalStarted && !IsStopping;

    [RelayCommand(CanExecute = nameof(CanStopRemoval))]
    private void StopRemoval()
    {
        if (CanStopRemoval())
        {
            IsStopping = true;
            CancelStep();
        }
    }

    [RelayCommand]
    private void Done()
    {
        if (Stage != FlowStage.Summary || Finished is not { } finished)
        {
            return;
        }

        Finished = null; // once
        _ = _session?.DisposeAsync().AsTask(); // already finished: releases its token sources only
        finished();
    }

    partial void OnStageChanged(FlowStage value) => _stageSince = Stopwatch.GetTimestamp();

    /// <summary>F-094 FR-3: the state of this run as text (UI thread; reads only).</summary>
    internal void Describe(StringBuilder text)
    {
        ReportText.Program(text, _program);
        text.AppendLine(CultureInfo.InvariantCulture, $"Stage: {Stage} ({StageTitle}); on this stage for {Elapsed(Stopwatch.GetElapsedTime(_stageSince))}; in the flow for {Elapsed(Stopwatch.GetElapsedTime(_createdAt))}");
        text.AppendLine(CultureInfo.InvariantCulture, $"Uninstaller: waited {ElapsedText}; background={IsUninstallerInBackground}; by hand={IsRemovedByHand}");
        text.AppendLine(CultureInfo.InvariantCulture, $"Search progress: {ScanDone} of {ScanTotal}");
        text.AppendLine(CultureInfo.InvariantCulture, $"Removal progress: {RemovalDone} of {RemovalTotal}; stopping={IsStopping}; {RemovalItemFull} {RemovalFilesText}");
        foreach (var step in Steps)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"Step {step.Id}: {step.State}");
        }

        if (_scan is { } scan)
        {
            var marked = Results?.Rows.Where(r => r.IsChecked).Select(r => r.Id).ToHashSet() ?? [];
            ReportText.Findings(text, scan, marked);
        }

        if (_finished is { } summary)
        {
            ReportText.Summary(text, summary);
        }
    }

    partial void OnIsStoppingChanged(bool value) => OnPropertyChanged(nameof(RemovalHint));

    private FlowStepItem NewStep(string id)
    {
        var key = $"Flow.Step.{id}";
        var name = _l[key];
        return new FlowStepItem(id, name == "[" + key + "]" ? id : name) { StateText = _l[$"Flow.State.{StepState.Pending}"] };
    }

    private void SetStep(string id, StepState state)
    {
        if (Steps.Find(s => s.Id == id) is { } item)
        {
            item.State = state;
            item.StateText = _l[$"Flow.State.{state}"];
        }
    }

    // UI thread.
    private void Apply(WorkflowEvent value)
    {
        if (Stage == FlowStage.Summary)
        {
            return;
        }

        switch (value)
        {
            case StepStateChanged changed:
                SetStep(changed.Step.Id, changed.State);
                if (changed.State == StepState.Running)
                {
                    Enter(changed.Step);
                }

                break;
            case UninstallerWaiting waiting:
                ElapsedText = Elapsed(waiting.Elapsed);
                TrackWindow(waiting);
                break;
            case ScanProgressed scan:
                ScanTotal = Math.Max(1, scan.Progress.TotalProviders);
                ScanDone = scan.Progress.CompletedProviders;
                ScanText = _l.Format("Flow.Scanned", scan.Progress.CompletedProviders, scan.Progress.TotalProviders);
                break;
            case AutoRemovalStarted refused:
                _autoRemoval = refused;
                OnPropertyChanged(nameof(RemovalHint));
                break;
            case RemovalProgressed removal:
                RemovalTotal = Math.Max(1, removal.Progress.Total);
                RemovalDone = removal.Progress.Current;
                RemovalText = _l.Format(removal.Progress.Erasing ? "Flow.ErasingCount" : "Flow.RemovalCount",
                    removal.Progress.Current, removal.Progress.Total);
                RemovalItemFull = removal.Progress.Erasing ? string.Empty : FindingText.Name(removal.Progress.Target, _l);
                RemovalItem = RemovalItemFull;
                RemovalFilesText = removal.Progress.ItemsTotal > 0
                    ? _l.Format("Flow.RemovalFiles", removal.Progress.ItemsDone, removal.Progress.ItemsTotal) : string.Empty;
                break;
        }
    }

    /// <summary>A window counts at once, its absence only after a while: windows open late and replace one another.</summary>
    private void TrackWindow(UninstallerWaiting waiting)
    {
        IsRemovedByHand = waiting.ByHand;
        if (waiting.HasWindow != false)
        {
            _noWindowSince = null;
            IsUninstallerInBackground = false;
            return;
        }

        _noWindowSince ??= waiting.Elapsed;
        IsUninstallerInBackground = waiting.Elapsed - _noWindowSince >= NoWindowDelay;
    }

    private void Enter(WorkflowStep step)
    {
        if (step.Kind == WorkflowStepKind.NativeUninstall)
        {
            _noWindowSince = null;
            IsUninstallerInBackground = false;
            IsRemovedByHand = false;
        }

        var stage = step.Kind switch
        {
            WorkflowStepKind.NativeUninstall => FlowStage.Uninstaller,
            WorkflowStepKind.Scan => FlowStage.Scan,
            WorkflowStepKind.Removal => FlowStage.Removal,
            WorkflowStepKind.Selection => (FlowStage?)null, // the screen comes with the scan result
            _ => FlowStage.Working,
        };
        if (stage is { } next)
        {
            StageTitle = StepName(step.Id);
            Stage = next;
        }

        if (step.Kind == WorkflowStepKind.Removal)
        {
            _removalStarted = true;
            StopRemovalCommand.NotifyCanExecuteChanged();
        }
    }

    private static string Elapsed(TimeSpan time) => time.ToString(time.TotalHours >= 1 ? @"h\:mm\:ss" : @"mm\:ss", CultureInfo.InvariantCulture);

    private async Task RunScanAsync(UninstallSession session)
    {
        try
        {
            var result = await session.RunUntilScanAsync(_abort.Token).ConfigureAwait(false);
            _ui.Post(() =>
            {
                if (result.Scan is { } scan)
                {
                    ShowResults(scan);
                }
                else
                {
                    ShowSummary(result.Finished!);
                }
            });
        }
        catch (Exception e)
        {
            _log.LogError(e, "The uninstall of {Program} failed.", _program.Id);
        }
    }

    /// <summary>A complete search that found nothing: the screen of the leftovers would only ask for one more press. An incomplete
    /// search and skipped findings are still shown.</summary>
    private bool NothingToChoose(WorkflowScan scan) => scan.ShownFor(_showOtherPrograms).IsEmpty && scan.Result.Status == Core.Scanning.ScanStatus.Completed;

    private void ShowResults(WorkflowScan scan)
    {
        if (_abort.IsCancellationRequested)
        {
            return;
        }

        if (_autoRemoval is not null)
        {
            // F-057 FR-8: the automatic removal is over; the removal of the list starts from a clean screen.
            _autoRemoval = null;
            _removalStarted = false;
            IsStopping = false;
            RemovalDone = 0;
            RemovalTotal = 1;
            RemovalText = RemovalItem = RemovalFilesText = string.Empty;
            RemovalItemFull = null;
            StopRemovalCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(RemovalHint));
        }

        _scan = scan;
        _found = scan.ShownFor(_showOtherPrograms).Length;
        if (NothingToChoose(scan))
        {
            _phase = DeclineAsync(); // an empty choice removes nothing
            return;
        }

        var results = new LeftoverResultsViewModel(scan, _program.DisplayName, NameOf, _showLowConfidence, _l, _useFileQuarantine,
            _showOtherPrograms, pathActions: _pathActions);
        results.RemoveRequested += selection =>
        {
            // At once, not with the step event: closing the window from here on is "closing during removal" (FR-11).
            StageTitle = Steps.Find(s => s.Id == WorkflowStep.RemovalId)?.Name ?? string.Empty;
            Stage = FlowStage.Removal;
            _phase = RemoveAsync(selection);
        };
        results.DeclineRequested += () => _phase = DeclineAsync();
        Results = results;
        StageTitle = Steps.Find(s => s.Id == WorkflowStep.SelectionId)?.Name ?? string.Empty;
        Stage = FlowStage.Selection;
    }

    private string NameOf(ProgramId id) => _snapshot.Programs.FirstOrDefault(p => p.Id == id)?.DisplayName ?? id.Value;

    private async Task RemoveAsync(IReadOnlySet<FindingId> selection)
    {
        try
        {
            var result = await _session!.ExecuteAsync(selection, _abort.Token).ConfigureAwait(false);
            if (result.Summary is { } summary)
            {
                _ui.Post(() => ShowSummary(summary));
            }
            else
            {
                // Cannot happen with the ids of this scan; nothing was removed.
                _log.LogError("The selection for {Program} was refused: {Rejection}.", _program.Id, result.Rejection);
                if (await _session.DeclineAsync().ConfigureAwait(false) is { } declined)
                {
                    _ui.Post(() => ShowSummary(declined));
                }
            }
        }
        catch (Exception e)
        {
            _log.LogError(e, "Removing the leftovers of {Program} failed.", _program.Id);
        }
    }

    private async Task DeclineAsync()
    {
        try
        {
            if (await _session!.DeclineAsync().ConfigureAwait(false) is { } summary)
            {
                _ui.Post(() => ShowSummary(summary));
            }
        }
        catch (Exception e)
        {
            _log.LogError(e, "Finishing the uninstall of {Program} failed.", _program.Id);
        }
    }

    private void ShowSummary(UninstallSummary summary)
    {
        _finished = summary;
        foreach (var record in summary.Steps)
        {
            SetStep(record.Step.Id, record.State);
        }

        SetStep("summary", StepState.Done);
        if (Results is { } results)
        {
            results.IsClosed = true;
        }

        Summary = new UninstallSummaryViewModel(summary, _found, _l, request =>
        {
            QuarantineRequest = request;
            Done(); // the flow is left first; the coordinator then opens the quarantine
        });
        StageTitle = Summary.Title;
        Stage = FlowStage.Summary;
    }
}
