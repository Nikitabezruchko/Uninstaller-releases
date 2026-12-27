using Microsoft.Extensions.Logging;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Shell;

namespace Uninstaller.App.Shell;

/// <summary>
/// F-078 FR-3..FR-7: "--uninstall &lt;path&gt;". The path is only the input of the owner lookup; what happens next is the ordinary
/// confirmation dialog (F-058). One request at a time, no queue. UI thread only.
/// </summary>
public sealed class ExternalUninstallHandler(
    Func<string, CancellationToken, Task<FileOwner>> resolve,
    IFileSystem files,
    ISystemEnvironment environment,
    IDialogService dialogs,
    Func<bool> isSettingsOpen,
    RemovalActivity activity,
    Func<Task> whenReady,
    Action bringToFront,
    Action<InstalledProgram> reveal,
    Func<InstalledProgram, Task> uninstall,
    ILocalizer localizer,
    ILogger<ExternalUninstallHandler> log) : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private int _handling;

    /// <summary>Never faults.</summary>
    public async Task HandleAsync(string path)
    {
        if (Interlocked.Exchange(ref _handling, 1) != 0)
        {
            log.LogInformation("Explorer menu: a request is being processed; {Path} is dropped.", Printable(path));
            return;
        }

        Task? shown = null;
        try
        {
            shown = await ProcessAsync(path, _stop.Token);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            // the application is closing
        }
        catch (Exception e)
        {
            log.LogError(e, "Explorer menu: the request for {Path} failed.", Printable(path));
        }
        finally
        {
            Volatile.Write(ref _handling, 0);
        }

        // The dialog or the removal started above: awaited outside the flag, the gates protect it from the next request.
        if (shown is not null)
        {
            try
            {
                await shown;
            }
            catch (Exception e)
            {
                log.LogError(e, "Explorer menu: the dialog or the removal failed.");
            }
        }
    }

    public void Dispose() => _stop.Cancel();

    private async Task<Task?> ProcessAsync(string path, CancellationToken ct)
    {
        if (!OpenRequest.IsValidSyntax(path) || !await Task.Run(() => IsLocalFile(path), ct))
        {
            log.LogWarning("Explorer menu: not an existing local .exe or .lnk file, ignored: {Path}.", Printable(path));
            return null;
        }

        bringToFront();
        await whenReady().WaitAsync(ct);
        if (!PassGates(out var refused))
        {
            return refused;
        }

        var owner = await resolve(path, ct);
        if (!PassGates(out refused)) // there were awaits since the first check
        {
            return refused;
        }

        if (owner.Program is not { } program)
        {
            log.LogInformation("Explorer menu: refused ({Refusal}) for {Path}.", owner.Refusal, Printable(path));
            return ShowAsync("ExplorerMenu.Refused." + owner.Refusal);
        }

        reveal(program);
        return uninstall(program);
    }

    private bool PassGates(out Task? message)
    {
        message = null;
        if (dialogs.IsShowing || isSettingsOpen())
        {
            log.LogInformation("Explorer menu: a dialog or the settings window is open; the request is dropped.");
            bringToFront();
            return false;
        }

        if (activity.IsBusy)
        {
            message = ShowAsync("ExplorerMenu.Busy");
            return false;
        }

        return true;
    }

    private Task ShowAsync(string textKey) =>
        dialogs.ShowAsync(new MessageDialogViewModel(localizer, DialogSeverity.Info, localizer["ExplorerMenu.Title"], localizer[textKey], log));

    private bool IsLocalFile(string path) =>
        environment.GetVolumeForPath(path) is { Kind: not VolumeKind.Network } && files.GetEntry(path) is { IsDirectory: false };

    private static string Printable(string path) =>
        new([.. path.Take(512).Select(c => char.IsControl(c) ? '?' : c)]);
}
