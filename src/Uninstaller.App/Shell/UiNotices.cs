using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Uninstaller.Core.Programs;

namespace Uninstaller.App.Shell;

/// <summary>
/// What the window tells after an action is over: a short message at the bottom (the toast) and which programs have just been removed, so
/// that the list can show their rows leaving. Informational only; nothing depends on it. UI thread only.
/// </summary>
public sealed partial class UiNotices : ObservableObject
{
    private readonly HashSet<ProgramId> _removed = [];

    /// <summary>The message on screen; null — none. The window hides it after a few seconds.</summary>
    [ObservableProperty]
    private string? _toast;

    public void Show(string text)
    {
        Toast = null; // the same text again is a new message
        Toast = text;
    }

    [RelayCommand]
    private void Dismiss() => Toast = null;

    public void AnnounceRemoved(ProgramId id) => _removed.Add(id);

    /// <summary>True once for every announced program.</summary>
    public bool TakeRemoved(ProgramId id) => _removed.Remove(id);
}
