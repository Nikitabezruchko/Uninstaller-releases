using Microsoft.Extensions.Logging;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;

namespace Uninstaller.App.SettingsWindow;

/// <summary>
/// F-062 FR-1, FR-6, FR-7: opens the settings window (one at a time) and drives it: window, then — if the quarantine folder changed —
/// the confirmation and the save. The window comes back after the confirmation unless the person was closing it, and after closing
/// only when something typed could not be saved. Runs on the UI thread: the awaits keep its context.
/// </summary>
public sealed class SettingsWindowService(
    IDialogService dialogs, Func<SettingsFormViewModel> createForm, ILocalizer l, ILogger<SettingsWindowService>? log = null)
{
    private int _open;

    /// <summary>True while the window (or its confirmation) is on screen.</summary>
    public bool IsOpen => Volatile.Read(ref _open) != 0;

    public async Task OpenAsync()
    {
        if (Interlocked.Exchange(ref _open, 1) != 0)
        {
            return;
        }

        SettingsFormViewModel? form = null;
        try
        {
            try
            {
                form = createForm();
            }
            catch (Exception e)
            {
                log?.LogError(e, "The settings window could not be opened (settings are not loaded).");
                return;
            }

            while (true)
            {
                var window = new SettingsDialogViewModel(form, l, log);
                var result = await dialogs.ShowAsync(window).ConfigureAwait(true);
                var folder = result?.Folder;
                var closing = result is null;
                if (closing)
                {
                    // Closed by the application: no questions on the way out, the folder stays as it was.
                    folder = window.ClosedByUser ? await form.CheckFolderOnCloseAsync().ConfigureAwait(true) : null;
                    await form.Pending.ConfigureAwait(true);
                    if (folder is null)
                    {
                        if (window.ClosedByUser && form.FailureCount > window.FailuresAtClose)
                        {
                            continue; // shows what could not be saved
                        }

                        return;
                    }
                }

                var answer = await dialogs.ShowAsync(new FolderChangeConfirmViewModel(l, folder!, log)).ConfigureAwait(true);
                if (answer is not { Confirmed: true })
                {
                    form.RevertFolder();
                    if (answer is null || closing)
                    {
                        return; // Esc, the cross or closing the application: the folder is not changed
                    }

                    continue;
                }

                if (await form.ApplyFolderAsync(folder!).ConfigureAwait(true) && closing)
                {
                    return;
                }
            }
        }
        catch (Exception e)
        {
            log?.LogError(e, "The settings window failed.");
        }
        finally
        {
            form?.Detach();
            Volatile.Write(ref _open, 0);
        }
    }
}
