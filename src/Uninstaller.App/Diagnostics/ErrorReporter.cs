using Microsoft.Extensions.Logging;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Diagnostics;

namespace Uninstaller.App.Diagnostics;

public enum ErrorOrigin
{
    UiThread,
    UnobservedTask,
    OtherThread,
}

/// <summary>
/// The one handler of unhandled exceptions (F-086 FR-10..FR-14). Order: Critical record with the stack first, then — except for
/// an exception of another thread, where the process ends anyway — the dialog through the dialog service. Never throws.
/// </summary>
public sealed class ErrorReporter(
    ILogger<ErrorReporter> log,
    IDialogService dialogs,
    ILocalizer localizer,
    ILogLocation logs,
    IShellLauncher shell,
    ErrorDialogGate gate,
    FileLoggerProvider fileLog)
{
    private static readonly TimeSpan FlushTimeout = TimeSpan.FromSeconds(2);

    public void Report(Exception exception, ErrorOrigin origin)
    {
        var entered = false;
        try
        {
            log.LogCritical(exception, "Unhandled exception ({Origin}).", origin);
            if (origin == ErrorOrigin.OtherThread)
            {
                fileLog.Flush(FlushTimeout); // the process ends; nothing may stay in the buffer
                return;
            }

            if (!gate.TryEnter())
            {
                return;
            }

            entered = true;
            var dialog = new ErrorDialogViewModel(localizer, logs.LogsPath, shell, log);
            _ = dialogs.ShowAsync(dialog).ContinueWith(
                task =>
                {
                    gate.Exit();
                    if (task.IsFaulted)
                    {
                        log.LogError(task.Exception, "The error dialog failed.");
                    }
                },
                TaskScheduler.Default);
            entered = false; // the continuation releases the gate
        }
        catch (Exception e)
        {
            // An error while reporting an error is swallowed: no new dialog, no loop (FR-14).
            try
            {
                if (entered)
                {
                    gate.Exit();
                }

                log.LogError(e, "Reporting an unhandled exception failed.");
            }
            catch (Exception)
            {
                // nothing more can be done
            }
        }
    }
}
