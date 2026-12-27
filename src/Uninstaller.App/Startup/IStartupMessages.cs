namespace Uninstaller.App.Startup;

/// <summary>Messages before the main window exists (no dialogs of F-014 yet): plain system message boxes.</summary>
public interface IStartupMessages
{
    void ShowLaunchBlocked();

    void ShowStartupFailure(string logsPath);

    /// <summary>F-078: the path could not be passed to the running instance.</summary>
    void ShowRequestNotSent();
}
