using Uninstaller.App.Dialogs;

namespace Uninstaller.App.Screens.Quarantine;

/// <summary>What the user chose in the result dialog of a restore or a purge (F-043 FR-7, FR-8).</summary>
public enum QuarantineResultAction
{
    Close,

    /// <summary>"Retry the conflicting files with 'Keep both'" (AC-8).</summary>
    RetryKeepBoth,

    /// <summary>"Retry" after the program catalog was loaded again (AC-9).</summary>
    RetryAfterCatalog,
}

/// <summary>The summary of a restore or a purge: counters in the text, one line per item that did not go through (reason and rule).
/// Closing by the cross or Esc is a null result = "Close".</summary>
public sealed class QuarantineResultDialogViewModel : DialogViewModel<Choice<QuarantineResultAction>>
{
    public QuarantineResultDialogViewModel(
        string title, string message, DialogSeverity severity, IReadOnlyList<DialogDetail> details,
        string closeLabel, string? keepBothLabel = null, string? retryLabel = null)
        : base(title, message, severity, details, null)
    {
        var buttons = new List<DialogButtonViewModel>();
        if (keepBothLabel is not null)
        {
            buttons.Add(CreateButton(keepBothLabel, () => Complete(new Choice<QuarantineResultAction>(QuarantineResultAction.RetryKeepBoth))));
        }

        if (retryLabel is not null)
        {
            buttons.Add(CreateButton(retryLabel, () => Complete(new Choice<QuarantineResultAction>(QuarantineResultAction.RetryAfterCatalog)), isPrimary: true));
        }

        buttons.Add(CreateButton(closeLabel, () => Complete(new Choice<QuarantineResultAction>(QuarantineResultAction.Close)), isPrimary: buttons.Count == 0, isCancel: true));
        SetButtons([.. buttons]);
    }
}
