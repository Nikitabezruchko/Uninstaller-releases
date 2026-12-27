namespace Uninstaller.App.Services;

/// <summary>Access to the UI thread for ViewModels and services; tests substitute a manual or immediate fake.</summary>
public interface IUiDispatcher
{
    /// <summary>True when the caller already runs on the UI thread.</summary>
    bool CheckAccess();

    /// <summary>Queues the action to the UI thread; never blocks the caller.</summary>
    void Post(Action action);
}
