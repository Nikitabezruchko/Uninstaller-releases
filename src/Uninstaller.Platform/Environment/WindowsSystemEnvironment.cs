using System.Runtime.InteropServices;
using System.Security.Principal;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Errors;
using Uninstaller.Platform.FileSystem;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.Environment;

/// <summary><see cref="ISystemEnvironment"/> on Win32 (F-003 FR-10, FR-26). Read-only; thread-safe.</summary>
public sealed class WindowsSystemEnvironment : ISystemEnvironment
{
    private readonly Lazy<string> _sid = new(ReadSid, LazyThreadSafetyMode.ExecutionAndPublication);

    public string CurrentUserSid => _sid.Value;

    public string UiCultureName
    {
        get
        {
            // The user's Windows UI language (LANGID), named by the OS: independent of CultureInfo in this process.
            var language = Kernel32.GetUserDefaultUILanguage();
            var buffer = new char[85]; // LOCALE_NAME_MAX_LENGTH
            int length;
            unsafe
            {
                fixed (char* p = buffer)
                {
                    length = Kernel32.LCIDToLocaleName(language, p, buffer.Length, 0);
                }
            }

            return length > 1
                ? new string(buffer, 0, length - 1)
                : throw NativeErrorMapper.Create(IoErrorKind.Other, "UiCultureName", $"No name for UI language {language}.", Marshal.GetLastPInvokeError());
        }
    }

    public string ExpandEnvironmentVariables(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length == 0)
        {
            return value;
        }

        var size = (uint)Math.Max(256, value.Length * 2);
        while (true)
        {
            var buffer = new char[size];
            uint needed;
            unsafe
            {
                fixed (char* p = buffer)
                {
                    needed = Kernel32.ExpandEnvironmentStrings(value, p, size);
                }
            }

            if (needed == 0)
            {
                throw NativeErrorMapper.Create(IoErrorKind.Other, value, "ExpandEnvironmentStrings failed.", Marshal.GetLastPInvokeError());
            }

            if (needed <= size)
            {
                return new string(buffer, 0, (int)needed - 1);
            }

            size = needed;
        }
    }

    public string? GetKnownFolder(KnownFolder folder)
    {
        if (!Enum.IsDefined(folder))
        {
            throw new ArgumentOutOfRangeException(nameof(folder), folder, "Undefined known folder.");
        }

        var path = folder switch
        {
            KnownFolder.SystemDrive => SystemDriveRoot(),
            KnownFolder.UserTemp => TempPath(),
            KnownFolder.ApplicationDirectory => AppContext.BaseDirectory,
            _ => ShellFolder(KnownFolderMap.IdOf(folder)!.Value),
        };
        return path is null || folder == KnownFolder.SystemDrive ? path : TrimTrailingSeparator(path);
    }

    public IReadOnlyList<VolumeInfo> GetVolumes() => VolumeQueries.AllVolumes(SystemDriveRoot());

    public VolumeInfo? GetVolumeForPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var qualified = (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\')
            || (path.StartsWith(@"\\", StringComparison.Ordinal) && !path.StartsWith(@"\\?\", StringComparison.Ordinal));
        return qualified ? VolumeQueries.VolumeFor(path, SystemDriveRoot()) : null;
    }

    public bool IsUniqueVolumeLetter(string driveRoot) =>
        VolumeQueries.IsDriveRoot(driveRoot) && VolumeQueries.IsUniqueLetter(driveRoot.ToUpperInvariant());

    public string? GetDriveAliasTarget(string driveRoot)
    {
        ArgumentNullException.ThrowIfNull(driveRoot);
        if (!VolumeQueries.IsDriveRoot(driveRoot))
        {
            throw new ArgumentException($"Not a drive root of the form \"X:\\\": '{driveRoot}'.", nameof(driveRoot));
        }

        return VolumeQueries.AliasTarget(char.ToUpperInvariant(driveRoot[0]) + @":\");
    }

    private static string ReadSid()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User?.Value ?? throw NativeErrorMapper.Create(IoErrorKind.Other, "CurrentUserSid", "The process user has no SID.");
        }
        catch (SystemException e)
        {
            // Win32Exception, SecurityException, UnauthorizedAccessException...: Platform throws only SystemIoException.
            throw new SystemIoException(IoErrorKind.Other, "CurrentUserSid", e.Message, innerException: e);
        }
    }

    private static string? ShellFolder(Guid id)
    {
        var hr = Shell32.SHGetKnownFolderPath(id, 0, IntPtr.Zero, out var raw);
        try
        {
            return hr >= 0 && raw != IntPtr.Zero ? Marshal.PtrToStringUni(raw) : null;
        }
        finally
        {
            if (raw != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(raw);
            }
        }
    }

    private static string? SystemDriveRoot()
    {
        var windows = ShellFolder(KnownFolderMap.IdOf(KnownFolder.Windows)!.Value);
        return windows is { Length: >= 3 } && VolumeQueries.IsDriveRoot(windows[..3]) ? char.ToUpperInvariant(windows[0]) + @":\" : null;
    }

    private static unsafe string? TempPath()
    {
        var buffer = new char[LiteralPath.MaxPathLength + 1];
        fixed (char* p = buffer)
        {
            var length = Kernel32.GetTempPath((uint)buffer.Length, p);
            return length == 0 || length > buffer.Length ? null : new string(buffer, 0, (int)length);
        }
    }

    private static string TrimTrailingSeparator(string path) =>
        path.Length > 3 && path.EndsWith('\\') ? path[..^1] : path;
}
