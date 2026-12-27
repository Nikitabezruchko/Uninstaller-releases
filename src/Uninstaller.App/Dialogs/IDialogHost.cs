namespace Uninstaller.App.Dialogs;

/// <summary>The surface that shows dialogs; called on the UI thread only. A seam for tests.</summary>
public interface IDialogHost
{
    DialogViewModel? Current { get; }

    void Present(DialogViewModel dialog);

    void Clear(DialogViewModel dialog);
}
