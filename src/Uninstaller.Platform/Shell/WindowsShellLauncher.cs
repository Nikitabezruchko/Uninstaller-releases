using System.Runtime.InteropServices;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.FileSystem;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.Shell;

/// <summary>
/// Opens things in the shell (F-086, F-025). The callers already decided what may be opened; this class checks again (defence in depth,
/// S-19): a folder must be an existing plain directory, a web address must be http/https without credentials;
/// the verb is fixed ("open"). Nothing is written.
/// </summary>
internal sealed class WindowsShellLauncher(IFileSystem fileSystem, ISystemEnvironment environment) : IShellLauncher
{
    private const int ShowNormal = 1;
    private const int ShellExecuteSuccessAbove = 32;
    private const uint CoInitApartmentThreaded = 2;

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

    public Task OpenLocationAsync(string path, bool isDirectory)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                OpenLocation(path, isDirectory);
                completion.SetResult();
            }
            catch (Exception e)
            {
                completion.SetException(e);
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private void OpenLocation(string path, bool isDirectory)
    {
        var literal = LocalPath(path);
        CheckLocation(literal, isDirectory);
        ThrowOnShellFailure(Shell32.CoInitializeEx(IntPtr.Zero, CoInitApartmentThreaded), literal.Display);
        try
        {
            if (isDirectory)
            {
                // The folder verb is explicit: never fall back to the default action of whatever now occupies the path.
                Execute(literal.Display, "The shell could not explore the folder.", verb: "explore");
            }
            else
            {
                SelectFile(literal);
            }
        }
        finally
        {
            Shell32.CoUninitialize();
        }
    }

    private LiteralPath LocalPath(string path)
    {
        LiteralPath literal;
        try
        {
            literal = LiteralPath.Parse(path);
        }
        catch (ArgumentException e)
        {
            throw new SystemIoException(IoErrorKind.InvalidPath, path, innerException: e);
        }

        if (literal.IsRoot || literal.Root.Length != 3 || environment.GetVolumeForPath(literal.Root) is not
            { Kind: VolumeKind.Fixed or VolumeKind.Removable or VolumeKind.Optical } volume
            || !volume.RootPath.Equals(literal.Root, StringComparison.OrdinalIgnoreCase)
            || !environment.IsUniqueVolumeLetter(literal.Root))
        {
            throw new SystemIoException(IoErrorKind.InvalidPath, path, "A local drive path is required.");
        }

        return literal;
    }

    private void CheckLocation(LiteralPath path, bool isDirectory)
    {
        var entry = fileSystem.GetQuarantineSource(path.Display)
            ?? throw new SystemIoException(IoErrorKind.NotFound, path.Display);
        if (entry.IsDirectory != isDirectory || entry.IsReparsePoint)
        {
            throw new SystemIoException(IoErrorKind.WrongEntryType, path.Display);
        }
    }

    private void SelectFile(LiteralPath path)
    {
        var item = IntPtr.Zero;
        try
        {
            ThrowOnShellFailure(Shell32.SHParseDisplayName(path.Display, IntPtr.Zero, out item, 0, out _), path.Display);
            // Recheck because parsing is a separate shell call. A zero item count selects the supplied item in its parent.
            CheckLocation(path, isDirectory: false);
            ThrowOnShellFailure(Shell32.SHOpenFolderAndSelectItems(item, 0, IntPtr.Zero, 0), path.Display);
        }
        finally
        {
            Marshal.FreeCoTaskMem(item);
        }
    }

    private static void ThrowOnShellFailure(int status, string path)
    {
        if (status < 0)
        {
            throw new SystemIoException(IoErrorKind.Other, path, "The shell could not show the location.", status);
        }
    }

    private static void Execute(string target, string failure, string verb = "open")
    {
        var result = Shell32.ShellExecute(IntPtr.Zero, verb, target, null, null, ShowNormal);
        if (result.ToInt64() <= ShellExecuteSuccessAbove)
        {
            throw new SystemIoException(IoErrorKind.Other, target, failure, (int)result.ToInt64());
        }
    }
}
