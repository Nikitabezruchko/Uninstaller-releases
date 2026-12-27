using Uninstaller.Core.Programs;

namespace Uninstaller.App.Screens.Inspector;

/// <summary>"Uninstall" (F-058). Without a handler the button stays disabled and does nothing (F-025 FR-9).</summary>
public interface IRemoveActionHandler
{
    /// <summary>The answers of <see cref="CanExecute"/> may have changed. Raised on any thread.</summary>
    event EventHandler? CanExecuteChanged
    {
        add { }
        remove { }
    }

    /// <summary>The tooltip of the disabled button.</summary>
    string UnavailableTipKey => "Inspector.Tip.Soon";

    bool CanExecute(InstalledProgram program);

    Task ExecuteAsync(InstalledProgram program);
}
