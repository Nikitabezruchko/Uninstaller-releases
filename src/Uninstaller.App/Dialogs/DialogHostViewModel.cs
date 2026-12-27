using CommunityToolkit.Mvvm.ComponentModel;

namespace Uninstaller.App.Dialogs;

/// <summary>The view of the overlay binds to <see cref="Current"/>; null — no dialog, no blur.</summary>
public sealed partial class DialogHostViewModel : ObservableObject, IDialogHost
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDialog))]
    private DialogViewModel? _current;

    /// <summary>True while a dialog is open: the window content is blurred and disabled only then.</summary>
    public bool HasDialog => Current is not null;

    public void Present(DialogViewModel dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        Current = dialog;
    }

    public void Clear(DialogViewModel dialog)
    {
        if (ReferenceEquals(Current, dialog))
        {
            Current = null;
        }
    }
}
