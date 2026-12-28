using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Uninstall;
using Uninstaller.App.Services;
using Uninstaller.App.Shell;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Reports;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.App.Screens.Batch;

/// <summary>A line of the queue (F-076 FR-10).</summary>
public sealed partial class BatchQueueItem : ObservableObject
{
    private readonly ILocalizer _l;

    [ObservableProperty]
    private BatchItemStatus _status = BatchItemStatus.Pending;

    [ObservableProperty]
    private string _statusText;

    public BatchQueueItem(InstalledProgram program, ILocalizer l)
    {
        _l = l;
        Program = program;
        Name = program.DisplayName;
        _statusText = l[$"Batch.Status.{BatchItemStatus.Pending}"];
    }

    public InstalledProgram Program { get; }

    public string Name { get; }

    internal void Set(BatchItemStatus status)
    {
        Status = status;
        StatusText = _l[$"Batch.Status.{status}"];
    }
}

/// <summary>The content of the right panel while the batch is on screen.</summary>
public sealed record BatchFlowPanel(BatchFlowViewModel Flow);

/// <summary>
/// F-076 FR-5, FR-9..FR-11: the batch on screen. The run (Core) uninstalls the programs one by one, then searches their leftovers together;
/// this screen shows both with the flow screen of F-061 and the queue with statuses, asks "continue or stop" after a failure, and ends with the overall summary. The
/// screen decides nothing about what is removed. Events and results reach the UI thread through the dispatcher.
/// </summary>
public sealed partial class BatchFlowViewModel : ScreenViewModel, IBatchHost, IProgress<BatchEvent>
{
    private readonly Func<InstalledProgram, UninstallFlowViewModel> _create;
    private readonly Action<UninstallFlowViewModel> _shown;
    private readonly IDialogService _dialogs;
    private readonly IUiDispatcher _ui;
    private readonly ILocalizer _l;
    private readonly ILogger _log;
    private readonly CancellationTokenSource _abort = new();
    private BatchRun? _run;
    private Task _task = Task.CompletedTask;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCurrent))]
    private UninstallFlowViewModel? _current;

    [ObservableProperty]
    private string _progressText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSummary), nameof(IsRunning))]
    [NotifyCanExecuteChangedFor(nameof(StopBatchCommand))]
    private BatchSummaryViewModel? _summary;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StopBatchCommand))]
    private bool _isStopping;

    /// <param name="create">The flow of one program (on any thread; no UI objects are touched).</param>
    /// <param name="shown">Runs on the UI thread when the flow becomes current (the icon is loaded there).</param>
    public BatchFlowViewModel(IReadOnlyList<InstalledProgram> queue, Func<InstalledProgram, UninstallFlowViewModel> create,
        Action<UninstallFlowViewModel> shown, IDialogService dialogs, IUiDispatcher ui, ILocalizer l, ILogger log)
    {
        ArgumentNullException.ThrowIfNull(queue);
        _create = create ?? throw new ArgumentNullException(nameof(create));
        _shown = shown ?? throw new ArgumentNullException(nameof(shown));
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _l = l ?? throw new ArgumentNullException(nameof(l));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        Queue = [.. queue.Select(p => new BatchQueueItem(p, l))];
        _progressText = l.Format("Batch.Progress.Preparing", queue.Count);
    }

    /// <summary>"Done" on the summary.</summary>
    public event Action? Finished;

    /// <summary>BUG-077-01: set when the summary was left to go to the quarantine.</summary>
    public Screens.Quarantine.QuarantineRequest? QuarantineRequest { get; private set; }

    public IReadOnlyList<BatchQueueItem> Queue { get; }

    public bool HasCurrent => Current is not null;

    public bool IsSummary => Summary is not null;

    public bool IsRunning => Summary is null;

    /// <summary>Starts the batch; returns at once (the run goes on the pool). Once.</summary>
    public void Start(BatchRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (_run is not null)
        {
            throw new InvalidOperationException("The batch flow is already started.");
        }

        _run = run;
        _task = Task.Run(() => RunAsync(run));
    }

    private UninstallFlowViewModel? _lastProgram;

    /// <summary>F-094 FR-3: the queue and the current (or last) program of the batch (UI thread; reads only).</summary>
    internal void Describe(StringBuilder text)
    {
        text.AppendLine(CultureInfo.InvariantCulture, $"Batch: {ProgressText}; stopping={IsStopping}; finished={IsSummary}");
        foreach (var item in Queue)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"{item.Status}: {item.Name}");
        }

        if ((Current ?? _lastProgram) is { } flow)
        {
            flow.Describe(text);
        }

        foreach (var item in Queue)
        {
            ReportText.Program(text, item.Program);
        }
    }

    partial void OnCurrentChanged(UninstallFlowViewModel? value) => _lastProgram = value ?? _lastProgram;

    void IProgress<BatchEvent>.Report(BatchEvent value) => _ui.Post(() => Apply(value));

    /// <summary>Pool thread (the run). The flow is created here and shown on the UI thread.</summary>
    IBatchProgramUi IBatchHost.Open(InstalledProgram program, int index, int count)
    {
        var flow = _create(program);
        flow.EnterBatchMode(() => _run?.CancelCurrentStep());
        _ui.Post(() =>
        {
            if (Summary is null)
            {
                _shown(flow);
                Current = flow;
            }
        });
        return flow;
    }

    /// <summary>FR-5. "Stop the batch" is on again: from here on it is about the leftovers.</summary>
    IBatchLeftoversUi IBatchHost.OpenLeftovers(IReadOnlyList<InstalledProgram> programs)
    {
        var flow = _create(programs[0]);
        flow.EnterBatchLeftovers(programs, () => _run?.CancelCurrentStep());
        _ui.Post(() =>
        {
            if (Summary is null)
            {
                IsStopping = _abort.IsCancellationRequested;
                ProgressText = _l["Batch.Progress.Leftovers"];
                Current = flow;
            }
        });
        return flow;
    }

    /// <summary>FR-8: closing the question — also by the closing of the window — is "stop the batch".</summary>
    async Task<BatchContinueAnswer> IBatchHost.AskContinueAsync(BatchFailure failure, CancellationToken ct)
    {
        var status = _l[$"Batch.Status.{failure.Status}"];
        if (failure.Status == BatchItemStatus.Failed && failure.Summary?.Native?.Reason is { } why)
        {
            status = $"{status} — {_l[$"Uninstall.Reason.{why}"]}";
        }

        var dialog = new BatchContinueViewModel(failure.Program.DisplayName, status, _l, _log);
        var answer = await _dialogs.ShowAsync(dialog, ct).ConfigureAwait(false);
        return answer is null ? BatchContinueAnswer.Stop : BatchContinueAnswer.Continue;
    }

    private bool CanStop() => Summary is null && !IsStopping;

    /// <summary>FR-9: always available while the batch runs. The current program ends by the rules of F-054 FR-18; the rest is not processed.</summary>
    [RelayCommand(CanExecute = nameof(CanStop))]
    private void StopBatch()
    {
        if (CanStop())
        {
            IsStopping = true;
            _run?.Stop();
        }
    }

    [RelayCommand]
    private void Done()
    {
        if (Summary is null || Finished is not { } finished)
        {
            return;
        }

        Finished = null; // once
        finished();
    }

    /// <summary>FR-9 (as F-061 FR-11): asks, aborts the run (the current item of a removal is finished first) and waits for it.</summary>
    public async Task<bool> ConfirmCloseAsync()
    {
        try
        {
            if (Summary is not null)
            {
                return true;
            }

            var dialog = new CloseDuringUninstallViewModel(Current is { Stage: FlowStage.Removal }, _l, _log);
            if (await _dialogs.ShowAsync(dialog) is null)
            {
                return false;
            }

            IsStopping = true;
            await _abort.CancelAsync();
            await _task;
            return true;
        }
        catch (Exception e)
        {
            _log.LogError(e, "Stopping the batch uninstall failed.");
            return false;
        }
    }

    private async Task RunAsync(BatchRun run)
    {
        try
        {
            var summary = await run.RunAsync(_abort.Token).ConfigureAwait(false);
            _ui.Post(() => ShowSummary(summary));
        }
        catch (Exception e)
        {
            _log.LogError(e, "The batch uninstall failed.");
        }
    }

    // UI thread.
    private void Apply(BatchEvent value)
    {
        if (value is not BatchItemChanged changed || changed.Index < 0 || changed.Index >= Queue.Count)
        {
            return;
        }

        Queue[changed.Index].Set(changed.Status);
        if (changed.Status == BatchItemStatus.Running)
        {
            ProgressText = _l.Format("Batch.Progress", changed.Index + 1, changed.Count, changed.Program.DisplayName);
        }
    }

    private void ShowSummary(BatchSummary summary)
    {
        for (var i = 0; i < summary.Items.Length && i < Queue.Count; i++)
        {
            Queue[i].Set(summary.Items[i].Status);
        }

        Current = null;
        _abort.Dispose(); // the run is over; ConfirmCloseAsync returns early from now on
        Summary = new BatchSummaryViewModel(summary, _l, request =>
        {
            QuarantineRequest = request;
            Done();
        });
        ProgressText = Summary.Title;
    }
}
