using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.Shell;

/// <summary>
/// Opens things in the shell (F-086, F-025). The callers already decided what may be opened; this class checks again (defence in depth,
/// S-19): a folder must be an existing plain directory, a web address must be http/https without credentials;
/// the verb is fixed ("open"). Nothing is written.
/// </summary>
internal sealed class WindowsShellLauncher(IFileSystem fileSystem) : IShellLauncher
{
    private const int ShowNormal = 1;
    private const int ShellExecuteSuccessAbove = 32;

    public void OpenFolder(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length < 3 || !System.IO.Path.IsPathFullyQualified(path) || path.Contains('"', StringComparison.Ordinal))
        {
            throw new SystemIoException(IoErrorKind.InvalidPath, path, "A fully qualified folder path is required.");
        }

        // Only a plain existing directory: never a file (it would be run with our rights) and never a link.
        var entry = fileSystem.GetEntry(path);
        if (entry is null)
        {
            throw new SystemIoException(IoErrorKind.NotFound, path, "The folder does not exist.");
        }

        if (!entry.IsDirectory || entry.IsReparsePoint)
        {
            throw new SystemIoException(IoErrorKind.WrongEntryType, path, "The path is not a plain directory.");
        }

        Execute(path, "The shell could not open the folder.");
    }

    public void OpenUrl(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!url.IsAbsoluteUri || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps) || url.Host.Length == 0 || url.UserInfo.Length != 0)
        {
            throw new SystemIoException(IoErrorKind.InvalidPath, url.OriginalString, "Only absolute http/https addresses without credentials can be opened.");
        }

        Execute(url.AbsoluteUri, "The shell could not open the address.");
    }

    private static void Execute(string target, string failure)
    {
        // "open" is fixed and no parameters are passed.
        var result = Shell32.ShellExecute(IntPtr.Zero, "open", target, null, null, ShowNormal);
        if (result.ToInt64() <= ShellExecuteSuccessAbove)
        {
            throw new SystemIoException(IoErrorKind.Other, target, failure, (int)result.ToInt64());
        }
    }
}
