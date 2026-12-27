using Microsoft.Extensions.Logging;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.Core.Updates;

namespace Uninstaller.App.Updates;

public sealed record InstallUpdateAnswer;

/// <summary>
/// F-081 FR-6: covers the shell while the update is verified and started, so that no removal can start. The work begins when the
/// dialog is really shown (another one may be before it in the queue). It asks nothing and the user cannot close it; closing the
/// application meanwhile cancels a start that has not happened yet.
/// </summary>
public sealed class InstallUpdateViewModel : DialogViewModel<InstallUpdateAnswer>
{
    private readonly CancellationTokenSource _abort = new();
    private readonly Func<CancellationToken, Task<UpdateInstallStatus>> _install;
    private bool _finished;

    public InstallUpdateViewModel(
        ILocalizer l, AppVersion version, Func<CancellationToken, Task<UpdateInstallStatus>> install, ILogger? log = null)
        : base(
            (l ?? throw new ArgumentNullException(nameof(l)))["Update.Installing.Title"],
            l.Format("Update.Installing.Message", version.ToString()),
            DialogSeverity.Info, null, log)
    {
        ArgumentNullException.ThrowIfNull(install);
        _install = install;
        Completed += () =>
        {
            if (!_finished)
            {
                _abort.Cancel();
            }
        };
    }

    /// <summary>Null — the dialog was cancelled before it was shown.</summary>
    public Task<UpdateInstallStatus>? Installation { get; private set; }

    protected override bool CanUserCancel() => false;

    internal override void OnShown()
    {
        if (Installation is null && !IsCompleted)
        {
            Installation = _install(_abort.Token);
            _ = CompleteAfterAsync(Installation);
        }
    }

    private async Task CompleteAfterAsync(Task installation)
    {
        // The status or the error is read by the owner from Installation.
        await installation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        _finished = true;
        Complete(new InstallUpdateAnswer());
    }
}
