namespace Uninstaller.Core.Abstractions;

/// <summary>Opens things in the Windows shell (F-086: the logs folder; F-025: folder and site — one interface, no second one).
/// Every method only opens a viewer; none of them runs a file taken from the registry (S-19).</summary>
public interface IShellLauncher
{
    /// <summary>Opens the folder in Explorer. Never runs a file: the path must be an existing directory, not a file and not a link.</summary>
    /// <exception cref="SystemIoException">The shell refused, the path is not a fully qualified path (InvalidPath) or is not a plain directory (WrongEntryType).</exception>
    void OpenFolder(string path);

    /// <summary>Shows an existing plain file or directory in Explorer. Files are selected, directories are browsed.</summary>
    Task OpenLocationAsync(string path, bool isDirectory);

    /// <summary>Opens an http/https address in the default browser (checked again by the implementation).</summary>
    /// <exception cref="SystemIoException">Not an absolute http/https address without credentials (InvalidPath), or the shell refused.</exception>
    void OpenUrl(Uri url);
}
