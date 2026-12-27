using System.Runtime.InteropServices;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Errors;
using Uninstaller.Platform.FileSystem;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.Environment;

/// <summary>Volumes, their type and file system, drive letter aliases (FR-10, FR-26). Read-only.</summary>
internal static unsafe class VolumeQueries
{
    private const int VolumeNameLength = 64;
    private const int PathBufferLength = 32_768;

    /// <summary>Every mount path of every volume (letters and folders) + network letters. subst letters are not volumes.</summary>
    public static List<VolumeInfo> AllVolumes(string? systemRoot)
    {
        var result = new List<VolumeInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        char* name = stackalloc char[VolumeNameLength];
        var find = Kernel32.FindFirstVolume(name, VolumeNameLength);
        if (find != Kernel32.InvalidHandleValue)
        {
            try
            {
                do
                {
                    foreach (var root in MountPaths(new string(name)))
                    {
                        if (seen.Add(root))
                        {
                            result.Add(Describe(root, systemRoot));
                        }
                    }
                }
                while (Kernel32.FindNextVolume(find, name, VolumeNameLength));
            }
            finally
            {
                Kernel32.FindVolumeClose(find);
            }
        }

        var drives = Kernel32.GetLogicalDrives();
        for (var letter = 0; letter < 26; letter++)
        {
            var root = $"{(char)('A' + letter)}:\\";
            if ((drives & (1u << letter)) != 0 && Kernel32.GetDriveType(root) == Native.DriveRemote && seen.Add(root))
            {
                result.Add(Describe(root, systemRoot));
            }
        }

        return result;
    }

    /// <summary>Volume containing path: GetVolumePathName root; alias letters (subst) and non-volumes — null.</summary>
    public static VolumeInfo? VolumeFor(string path, string? systemRoot)
    {
        var buffer = new char[PathBufferLength];
        bool ok;
        fixed (char* p = buffer)
        {
            ok = Kernel32.GetVolumePathName(LiteralPath.ToExtended(path), p, (uint)buffer.Length);
        }

        if (!ok)
        {
            return null;
        }

        var root = LiteralPath.FromExtended(new string(buffer, 0, Array.IndexOf(buffer, '\0')));
        if (!root.EndsWith('\\'))
        {
            root += "\\";
        }

        if (root.StartsWith(@"\\", StringComparison.Ordinal) || Kernel32.GetDriveType(root) == Native.DriveRemote)
        {
            var (fileSystem, readOnly) = FileSystemOf(root);
            return new VolumeInfo(root, VolumeKind.Network, fileSystem, false, readOnly);
        }

        if (IsDriveRoot(root) && AliasTarget(root) is not null)
        {
            return null;
        }

        char* volume = stackalloc char[VolumeNameLength];
        return Kernel32.GetVolumeNameForVolumeMountPoint(root, volume, VolumeNameLength) ? Describe(root, systemRoot) : null;
    }

    /// <summary>QueryDosDevice("X:"): the alias folder, null for a volume/network/undefined letter, Other for "cannot tell".</summary>
    public static string? AliasTarget(string driveRoot) =>
        DeviceTarget(driveRoot) is { } target ? ParseDosDeviceTarget(target, driveRoot) : null;

    public static bool IsUniqueLetter(string root)
    {
        var drives = Kernel32.GetLogicalDrives();
        var index = root[0] - 'A';
        if ((drives & (1u << index)) == 0 || DeviceTarget(root) is not { } target
            || !target.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        for (var i = 0; i < 26; i++)
        {
            if (i == index || (drives & (1u << i)) == 0)
            {
                continue;
            }

            var other = DeviceTarget($"{(char)('A' + i)}:\\");
            if (other is null || target.Equals(other, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static string? DeviceTarget(string driveRoot)
    {
        var device = driveRoot[..2];
        var size = 1024;
        while (true)
        {
            var buffer = new char[size];
            uint length;
            fixed (char* p = buffer)
            {
                length = Kernel32.QueryDosDevice(device, p, (uint)size);
            }

            if (length == 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == Win32Error.FileNotFound)
                {
                    return null;
                }

                if (error == Win32Error.InsufficientBuffer && size < PathBufferLength * 2)
                {
                    size *= 4;
                    continue;
                }

                throw NativeErrorMapper.Create(IoErrorKind.Other, driveRoot, "QueryDosDevice failed.", error);
            }

            var end = Array.IndexOf(buffer, '\0');
            return new string(buffer, 0, end < 0 ? (int)length : end);
        }
    }

    /// <summary>"\??\C:\dir" → "C:\dir"; "\??\UNC\s\sh" → "\\s\sh"; a device (volume, network redirector) → null; else Other.</summary>
    public static string? ParseDosDeviceTarget(string target, string driveRoot)
    {
        if (target.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            var path = target[4..];
            if (path.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase))
            {
                path = @"\\" + path[4..];
            }

            return path.TrimEnd('\\');
        }

        if (target.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
        {
            var rest = target[8..];
            if (!rest.Contains('\\', StringComparison.Ordinal)
                || rest.StartsWith(@"LanmanRedirector\", StringComparison.OrdinalIgnoreCase)
                || rest.StartsWith(@"Mup\", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        throw NativeErrorMapper.Create(IoErrorKind.Other, driveRoot, $"Cannot tell what the drive letter is: '{target}'.");
    }

    public static bool IsDriveRoot(string root) =>
        root.Length == 3 && char.IsAsciiLetter(root[0]) && root[1] == ':' && root[2] == '\\';

    private static VolumeInfo Describe(string root, string? systemRoot)
    {
        var kind = Kernel32.GetDriveType(root) switch
        {
            Native.DriveFixed => VolumeKind.Fixed,
            Native.DriveRemovable => VolumeKind.Removable,
            Native.DriveRemote => VolumeKind.Network,
            Native.DriveCdRom => VolumeKind.Optical,
            _ => VolumeKind.Other,
        };
        var isSystem = systemRoot is not null && root.Equals(systemRoot, StringComparison.OrdinalIgnoreCase);
        var (fileSystem, readOnly) = FileSystemOf(root);
        return new VolumeInfo(root, kind, fileSystem, isSystem, readOnly);
    }

    /// <summary>File system name and FILE_READ_ONLY_VOLUME; (null, false) if the volume cannot be queried (e.g. locked).</summary>
    private static (string? Name, bool ReadOnly) FileSystemOf(string root)
    {
        char* name = stackalloc char[VolumeNameLength];
        return Kernel32.GetVolumeInformation(root, null, 0, out _, out _, out var flags, name, VolumeNameLength)
            ? (new string(name), (flags & Native.FileReadOnlyVolume) != 0)
            : (null, false);
    }

    private static List<string> MountPaths(string volumeName)
    {
        var size = 1024;
        while (true)
        {
            var buffer = new char[size];
            bool ok;
            uint needed;
            fixed (char* p = buffer)
            {
                ok = Kernel32.GetVolumePathNamesForVolumeName(volumeName, p, (uint)size, out needed);
            }

            if (ok)
            {
                return [.. new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries)];
            }

            if (Marshal.GetLastPInvokeError() == Win32Error.MoreData && size < PathBufferLength * 4)
            {
                size = Math.Max((int)needed, size * 2);
                continue;
            }

            return [];
        }
    }
}
