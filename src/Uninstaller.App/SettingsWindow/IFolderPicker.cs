using System.IO;
using Microsoft.Win32;

namespace Uninstaller.App.SettingsWindow;

/// <summary>F-062 FR-9: the system folder picker (an OS dialog, called on the UI thread). A seam for tests.</summary>
public interface IFolderPicker
{
    /// <summary>The chosen folder, or null when the user cancelled.</summary>
    string? PickFolder(string? initialFolder);
}

public sealed class WpfFolderPicker : IFolderPicker
{
    public string? PickFolder(string? initialFolder)
    {
        var dialog = new OpenFolderDialog { Multiselect = false };
        if (!string.IsNullOrWhiteSpace(initialFolder) && Path.IsPathFullyQualified(initialFolder))
        {
            dialog.InitialDirectory = initialFolder;
        }

        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }
}
