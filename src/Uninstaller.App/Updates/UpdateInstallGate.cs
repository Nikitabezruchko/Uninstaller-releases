using Uninstaller.App.Services;
using Uninstaller.Core.Updates;

namespace Uninstaller.App.Updates;

/// <summary>
/// F-081 FR-6: the one place that says "no installation now" — a removal scenario, an operation on the quarantine or the
/// unfinished reconciliation. The sources are read on the UI thread; "cannot tell" is blocked.
/// </summary>
public sealed class UpdateInstallGate(
    Func<bool> removalIsBusy, Func<bool> operationIsRunning, Func<bool> isReconciling, IUiDispatcher ui) : IUpdateInstallGate
{
    public Task<bool> IsBlockedAsync()
    {
        if (ui.CheckAccess())
        {
            return Task.FromResult(IsBlocked());
        }

        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Post(() => answer.TrySetResult(IsBlocked()));
        return answer.Task;
    }

    private bool IsBlocked()
    {
        try
        {
            return removalIsBusy() || operationIsRunning() || isReconciling();
        }
#pragma warning disable CA1031 // Fail closed.
        catch (Exception)
#pragma warning restore CA1031
        {
            return true;
        }
    }
}
