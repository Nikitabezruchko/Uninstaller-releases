using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;

namespace Uninstaller.Core.Updates;

public enum UpdateInstallStatus
{
    Started,
    Blocked,
    Damaged,
    StartFailed,
    Failed,

    /// <summary>The updates folder holds something besides the package: the user has to remove it.</summary>
    FolderNotClean,
}

/// <summary>FR-6: true while a removal or a quarantine operation is running.</summary>
public interface IUpdateInstallGate
{
    Task<bool> IsBlockedAsync();
}

/// <summary>
/// F-081 FR-6: verifies the package through a handle that stays open until the process exists, asks the gate last, starts the
/// package by its full path and does not wait for it. The caller has the user's consent (the press on the banner) and then closes the app.
/// </summary>
public sealed class UpdateInstaller(
    UpdateConfig config, UpdateFolder folder, IUpdateFiles files, IProcessRunner runner, IUpdateInstallGate gate,
    IJournal journal, ILogger<UpdateInstaller> log)
{
    /// <summary>Inno Setup: progress only, no wizard pages, no reboot; /RELAUNCH is ours (installer\Uninstaller.iss).</summary>
    public const string Arguments = "/SILENT /NORESTART /RELAUNCH=1";

    /// <summary>The updates folder, to name it in the message about foreign files.</summary>
    public string FolderPath => folder.Root;

    public Task<UpdateInstallStatus> InstallAsync(UpdateManifest manifest, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        // Folder checks and the first open of a new EXE (antivirus) may stall: never on the UI thread.
        return Task.Run(() => InstallCoreAsync(manifest, cancellationToken), CancellationToken.None);
    }

    private async Task<UpdateInstallStatus> InstallCoreAsync(UpdateManifest manifest, CancellationToken cancellationToken)
    {
        try
        {
            if (!config.IsActive || manifest.Version.CompareTo(config.Current) <= 0 || !folder.Prepare())
            {
                return UpdateInstallStatus.Failed;
            }

            var path = folder.FileFor(manifest.Version);
            IPinnedFile pin;
            try
            {
                pin = files.OpenPinned(path);
            }
            catch (SystemIoException e)
            {
                log.LogWarning(e, "The update package cannot be opened: {Reason}", e.Kind);

                // A file that is busy (an antivirus scan) or cannot be read is not damaged: it stays and can be tried again.
                return e.Kind is IoErrorKind.Busy or IoErrorKind.AccessDenied or IoErrorKind.Other
                    ? UpdateInstallStatus.Failed
                    : UpdateInstallStatus.Damaged;
            }

            using (pin)
            {
                if (await UpdatePackage.MatchesAsync(pin.Content, manifest, cancellationToken).ConfigureAwait(false))
                {
                    // The folder is the installer's own directory: a DLL next to it would be loaded with administrator rights.
                    if (!folder.HoldsOnly(path))
                    {
                        log.LogWarning("The updates folder holds something besides the package; the installer is not started.");
                        return UpdateInstallStatus.FolderNotClean;
                    }

                    if (await gate.IsBlockedAsync().ConfigureAwait(false))
                    {
                        return UpdateInstallStatus.Blocked;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    return await StartAsync(manifest, path).ConfigureAwait(false);
                }
            }

            folder.Delete(path); // the pin is released
            return UpdateInstallStatus.Damaged;
        }
#pragma warning disable CA1031 // FR-7: an error of the update never breaks the application.
        catch (Exception e)
#pragma warning restore CA1031
        {
            log.LogWarning(e, "The update was not installed.");
            return UpdateInstallStatus.Failed;
        }
    }

    // RunAsync waits for the whole process tree, so only the first report ("the process exists") is awaited. The user's token
    // has no effect from here on.
    private async Task<UpdateInstallStatus> StartAsync(UpdateManifest manifest, string path)
    {
        using var stopWaiting = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ProcessRunResult? ended = null;
        Task<ProcessRunResult> run;
        try
        {
            run = runner.RunAsync(path, Arguments, new FirstReport(started), stopWaiting.Token);
            await Task.WhenAny(run, started.Task).ConfigureAwait(false);
            if (run.IsCompleted)
            {
                ended = await run.ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // A runner that throws has not reported a start.
        catch (Exception e)
#pragma warning restore CA1031
        {
            log.LogWarning(e, "The update installer could not be started.");
            await JournalAsync(manifest, JournalResult.Error).ConfigureAwait(false);
            return UpdateInstallStatus.StartFailed;
        }

        if (ended is { State: ProcessRunState.StartFailed })
        {
            log.LogWarning("The update installer could not be started: error {Error}.", ended.SystemError);
            await JournalAsync(manifest, JournalResult.Error).ConfigureAwait(false);
            return UpdateInstallStatus.StartFailed;
        }

        await JournalAsync(manifest, JournalResult.Ok).ConfigureAwait(false);
        await stopWaiting.CancelAsync().ConfigureAwait(false); // the installer keeps running
        try
        {
            await run.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // the wait ended
        }

        return UpdateInstallStatus.Started;
    }

    private async Task JournalAsync(UpdateManifest manifest, JournalResult result)
    {
        var written = await journal.WriteAsync(new JournalEntry(JournalActionKind.UpdateInstallStarted, result)
        {
            Data = new Dictionary<string, string>
            {
                ["from"] = config.Current.ToString(),
                ["to"] = manifest.Version.ToString(),
                ["verification"] = "signature+sha256",
            },
        }).ConfigureAwait(false);
        if (!written.Succeeded)
        {
            log.LogError("The journal record of the update could not be written: {Error}.", written.Error);
        }
    }

    private sealed class FirstReport(TaskCompletionSource started) : IProgress<UninstallerProgress>
    {
        public void Report(UninstallerProgress value) => started.TrySetResult();
    }
}
