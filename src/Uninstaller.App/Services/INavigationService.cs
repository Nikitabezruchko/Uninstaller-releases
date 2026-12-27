using System.ComponentModel;
using Uninstaller.App.Shell;

namespace Uninstaller.App.Services;

/// <summary>Screen navigation of the shell (F-013 FR-11, ADR-007 p.3). A screen is a ViewModel; its view is chosen by type.</summary>
public interface INavigationService : INotifyPropertyChanged
{
    ScreenViewModel? CurrentScreen { get; }

    bool CanGoBack { get; }

    /// <summary>addToHistory: the current screen (if any) is pushed to the history; otherwise it is replaced and the history is unchanged.</summary>
    void NavigateTo(ScreenViewModel screen, bool addToHistory = true);

    /// <summary>False and no change when the history is empty.</summary>
    bool GoBack();

    /// <summary>The current screen stays.</summary>
    void ClearHistory();
}
