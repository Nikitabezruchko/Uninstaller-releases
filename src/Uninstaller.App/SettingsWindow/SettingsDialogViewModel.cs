using Microsoft.Extensions.Logging;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;

namespace Uninstaller.App.SettingsWindow;

/// <summary>
/// F-062 FR-1, FR-3, FR-5: the settings window as a dialog of F-014, without buttons: the form saves every change at once. An accepted
/// change of the quarantine folder completes the dialog with <see cref="SettingsDialogResult"/> (the dialog service shows one dialog at a
/// time, so the confirmation cannot be shown on top of it). Closing by the cross, Esc or the application is a null result; the typed
/// valid numbers are saved on the way out.
/// </summary>
public sealed class SettingsDialogViewModel : DialogViewModel<SettingsDialogResult>
{
    private readonly SettingsFormViewModel _form;

    public SettingsDialogViewModel(SettingsFormViewModel form, ILocalizer l, ILogger? log = null)
        : base((l ?? throw new ArgumentNullException(nameof(l)))["Settings.Title"], null, null, null, log)
    {
        _form = form ?? throw new ArgumentNullException(nameof(form));
        Body = form;
        form.UpdateRequested += OnUpdateRequested;
        form.FolderApproved += OnFolderApproved;
        l.PropertyChanged += OnLanguageChanged;
        Completed += () =>
        {
            form.UpdateRequested -= OnUpdateRequested;
            form.FolderApproved -= OnFolderApproved;
            l.PropertyChanged -= OnLanguageChanged;
        };

        void OnLanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => Title = l["Settings.Title"];
    }

    /// <summary>True when the person closed the window (not the application on its way out).</summary>
    public bool ClosedByUser { get; private set; }

    /// <summary><see cref="SettingsFormViewModel.FailureCount"/> at the moment of closing.</summary>
    internal int FailuresAtClose { get; private set; }

    protected override void OnUserCancel() => ClosedByUser = true;

    // Synchronous, before the window goes away: the application may exit right after.
    protected override void SetCancelledResult()
    {
        FailuresAtClose = _form.FailureCount;
        _form.CommitNumbers();
        base.SetCancelledResult();
    }

    private void OnFolderApproved(string folder) => Complete(new SettingsDialogResult(folder));

    private void OnUpdateRequested()
    {
        ClosedByUser = true;
        Cancel();
    }
}

/// <summary>FR-6: the answer of the confirmation. Back reopens the window; Esc, the cross and closing the application are a null result.</summary>
public sealed record FolderChangeAnswer(bool Confirmed);

/// <summary>FR-6: a plain (not dangerous) confirmation of a change of the quarantine folder.</summary>
public sealed class FolderChangeConfirmViewModel : DialogViewModel<FolderChangeAnswer>
{
    public FolderChangeConfirmViewModel(ILocalizer l, string newFolder, ILogger? log = null)
        : base(
            (l ?? throw new ArgumentNullException(nameof(l)))["Settings.Confirm.Title"],
            l.Format("Settings.Confirm.Message", newFolder),
            DialogSeverity.Info, null, log)
    {
        SetButtons(
            CreateButton(l["Dialog.Cancel"], () => Complete(new FolderChangeAnswer(false)), isCancel: true),
            CreateButton(l["Settings.Confirm.Accept"], () => Complete(new FolderChangeAnswer(true)), isPrimary: true));
    }
}
