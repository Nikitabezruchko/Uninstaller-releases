namespace Uninstaller.App.SettingsWindow;

/// <summary>F-062 FR-8: is an operation running that has already chosen the quarantine folder? Cheap, in memory.</summary>
public interface IOperationActivity
{
    bool IsOperationRunning { get; }
}

/// <summary>
/// The sources of the sign (read lazily: the removal coordinator itself depends on the shell, which opens this window):
/// the removal flow (F-054 workflow and F-061 coordinator, including the confirmation and the flow screen), a manual purge or restore on
/// the quarantine screen (F-043), and the store itself — a live removal session, a restore, an age or limit purge (F-041, F-042),
/// which also runs in the background.
/// </summary>
public sealed class RunningOperations(Func<bool> removalIsBusy, Func<bool> quarantineScreenIsBusy, Func<bool> storeIsInUse) : IOperationActivity
{
    public bool IsOperationRunning => removalIsBusy() || quarantineScreenIsBusy() || storeIsInUse();
}
