using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace Uninstaller.App.Dialogs;

/// <summary>
/// A modal dialog (F-014). Cancel (cross, Esc, window closing, caller's token, an exception in a button) is a null result,
/// never one of the answers. The first completion wins; later ones are ignored.
/// </summary>
public abstract class DialogViewModel : ObservableObject
{
    private readonly ILogger? _logger;
    private int _completed;

    protected DialogViewModel(string title, string? message, DialogSeverity? severity, IReadOnlyList<DialogDetail>? details, ILogger? logger)
    {
        ArgumentNullException.ThrowIfNull(title);
        _logger = logger;
        Title = title;
        Message = message;
        Severity = severity;
        Details = details ?? [];
        Body = string.IsNullOrEmpty(message) && severity is null && Details.Count == 0
            ? null
            : new DialogTextBody(message, severity, Details);
        CancelCommand = new RelayCommand(
            () =>
            {
                if (CanUserCancel())
                {
                    OnUserCancel();
                    Cancel();
                }
            },
            CanUserCancel);
        AcceptDefaultCommand = new RelayCommand(
            () => DefaultButton?.Command.Execute(null),
            () => DefaultButton is not null);
    }

    private string _title = string.Empty;

    public string Title
    {
        get => _title;
        protected set => SetProperty(ref _title, value);
    }

    public string? Message { get; }

    public DialogSeverity? Severity { get; }

    public IReadOnlyList<DialogDetail> Details { get; }

    /// <summary>Content between the title and the buttons; a feature may put its own ViewModel here and a DataTemplate for it. Null — no body.</summary>
    public object? Body { get; protected set; }

    public IReadOnlyList<DialogButtonViewModel> Buttons { get; private set; } = [];

    /// <summary>Enter and the start focus (<see cref="DialogDefaults.Pick"/>); null — none.</summary>
    public DialogButtonViewModel? DefaultButton { get; private set; }

    public IRelayCommand CancelCommand { get; }

    public IRelayCommand AcceptDefaultCommand { get; }

    internal bool IsCompleted => Volatile.Read(ref _completed) != 0;

    internal event Action? Completed;

    /// <summary>The cross and Esc (<see cref="CancelCommand"/>) only; window closing, the caller's token and <see cref="IDialogService.CancelAll"/>
    /// always cancel. A dialog that works (F-062: checking and saving) says no here.</summary>
    protected virtual bool CanUserCancel() => true;

    /// <summary>Called before the cross or Esc cancels the dialog.</summary>
    protected virtual void OnUserCancel()
    {
    }

    protected void NotifyCancelStateChanged() => CancelCommand.NotifyCanExecuteChanged();

    /// <summary>UI thread: the dialog has become the current one of the host. An exception here cancels the dialog.</summary>
    internal virtual void OnShown()
    {
    }

    /// <summary>Thread-safe; completes with "cancelled" unless a result is already set.</summary>
    internal void Cancel()
    {
        if (TryClaim())
        {
            SetCancelledResult();
            Completed?.Invoke();
        }
    }

    /// <summary>A button whose action runs under a guard: an exception is logged and cancels the dialog (null for the caller).</summary>
    protected DialogButtonViewModel CreateButton(string label, Action onClick, bool isPrimary = false, bool isDanger = false, bool isCancel = false)
    {
        ArgumentNullException.ThrowIfNull(onClick);
        var command = new RelayCommand(() =>
        {
            try
            {
                onClick();
            }
            catch (Exception e)
            {
                _logger?.LogError(e, "Dialog '{Title}' button '{Label}' failed; the dialog is cancelled.", Title, label);
                Cancel();
            }
        });
        return new DialogButtonViewModel(label, isPrimary, isDanger, isCancel, command);
    }

    protected void SetButtons(params DialogButtonViewModel[] buttons)
    {
        Buttons = buttons;
        DefaultButton = DialogDefaults.Pick(buttons);
        AcceptDefaultCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Overrides <see cref="DialogDefaults.Pick"/> after <see cref="SetButtons"/>: a dialog whose main button starts a
    /// removal keeps Enter and the start focus on the way out (F-058 FR-5).</summary>
    protected void SetDefaultButton(DialogButtonViewModel? button)
    {
        DefaultButton = button;
        AcceptDefaultCommand.NotifyCanExecuteChanged();
    }

    /// <summary>True for the single caller that gets to complete the dialog.</summary>
    protected bool TryClaim() => Interlocked.Exchange(ref _completed, 1) == 0;

    protected void RaiseCompleted() => Completed?.Invoke();

    protected abstract void SetCancelledResult();
}

/// <summary>A dialog with a reference-type result: default(struct) could look like an answer, null cannot (S-12).</summary>
public abstract class DialogViewModel<TResult> : DialogViewModel
    where TResult : class
{
    private readonly TaskCompletionSource<TResult?> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected DialogViewModel(string title, string? message, DialogSeverity? severity, IReadOnlyList<DialogDetail>? details, ILogger? logger)
        : base(title, message, severity, details, logger)
    {
    }

    internal Task<TResult?> Result => _result.Task;

    /// <summary>The answer chosen by a button. Ignored if the dialog is already completed.</summary>
    protected void Complete(TResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (TryClaim())
        {
            _result.TrySetResult(result);
            RaiseCompleted();
        }
    }

    protected override void SetCancelledResult() => _result.TrySetResult(null);
}
