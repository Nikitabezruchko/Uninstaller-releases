namespace Uninstaller.App.Shell;

/// <summary>Asked before the main window closes (F-061 FR-11).</summary>
public interface IWindowCloseGuard
{
    bool NeedsConfirmation { get; }

    /// <summary>True — the window may close now: whatever was running has been stopped. Never throws.</summary>
    Task<bool> ConfirmCloseAsync();
}
