using System.ComponentModel;
using Uninstaller.App.Shell;

namespace Uninstaller.App.Services;

/// <summary>
/// Thread-safe navigation state. PropertyChanged is raised on the caller's thread, outside the lock; the shell ViewModel
/// moves it to the UI thread.
/// </summary>
public sealed class NavigationService : INavigationService
{
    private readonly Lock _gate = new();
    private readonly Stack<ScreenViewModel> _history = new();
    private ScreenViewModel? _current;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ScreenViewModel? CurrentScreen
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public bool CanGoBack
    {
        get
        {
            lock (_gate)
            {
                return _history.Count > 0;
            }
        }
    }

    public void NavigateTo(ScreenViewModel screen, bool addToHistory = true)
    {
        ArgumentNullException.ThrowIfNull(screen);
        lock (_gate)
        {
            if (addToHistory && _current is not null)
            {
                _history.Push(_current);
            }

            _current = screen;
        }

        Raise(nameof(CurrentScreen));
        Raise(nameof(CanGoBack));
    }

    public bool GoBack()
    {
        lock (_gate)
        {
            if (_history.Count == 0)
            {
                return false;
            }

            _current = _history.Pop();
        }

        Raise(nameof(CurrentScreen));
        Raise(nameof(CanGoBack));
        return true;
    }

    public void ClearHistory()
    {
        lock (_gate)
        {
            _history.Clear();
        }

        Raise(nameof(CanGoBack));
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
