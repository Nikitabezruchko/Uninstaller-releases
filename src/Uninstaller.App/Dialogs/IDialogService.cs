namespace Uninstaller.App.Dialogs;

/// <summary>Shows modal dialogs from any thread and returns the answer as a task (ADR-007 p.4; the token extends it).</summary>
public interface IDialogService
{
    /// <summary>
    /// null = cancel (cross, Esc, window closing, cancelled token, an exception in the dialog). The result is a reference type:
    /// default(struct) must never look like an answer (S-12).
    /// </summary>
    Task<TResult?> ShowAsync<TResult>(DialogViewModel<TResult> dialog, CancellationToken cancellationToken = default)
        where TResult : class;

    /// <summary>A dialog is on screen or waits for its turn.</summary>
    bool IsShowing { get; }

    /// <summary>Active and queued dialogs complete with null (FR-12).</summary>
    void CancelAll();
}
