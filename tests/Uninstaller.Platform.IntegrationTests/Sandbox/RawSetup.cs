using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Uninstaller.Platform.IntegrationTests.Sandbox;

/// <summary>
/// Raw Win32 setup for tests (NOT the contract under test). Callers must pass only sandbox paths (TestSandbox.EnsureInside);
/// every path is used in the "\\?\" form and the last segment is never followed.
/// </summary>
internal static unsafe partial class RawSetup
{
    private const uint GenericWrite = 0x4000_0000;
    private const uint FileReadAttributes = 0x80;
    private const uint FileWriteAttributes = 0x100;
    private const uint ShareAll = 7;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x0200_0000;
    private const uint OpenReparsePoint = 0x0020_0000;
    private const uint FsctlSetReparsePoint = 0x0009_00A4;
    private const uint InvalidFileAttributes = 0xFFFF_FFFF;
    private static readonly IntPtr HkeyCurrentUser = new(unchecked((int)0x8000_0001));

    public static string Extended(string path) => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path : @"\\?\" + path;

    public static void CreateJunction(string path, string target)
    {
        Directory.CreateDirectory(Extended(path));
        using var handle = Open(path, GenericWrite);
        var substitute = @"\??\" + target;
        var substituteBytes = (substitute.Length + 1) * 2;
        var printBytes = (target.Length + 1) * 2;
        var dataLength = 8 + substituteBytes + printBytes;
        var buffer = new byte[8 + dataLength];
        fixed (byte* p = buffer)
        {
            *(uint*)p = 0xA000_0003;
            *(ushort*)(p + 4) = (ushort)dataLength;
            *(ushort*)(p + 8) = 0;
            *(ushort*)(p + 10) = (ushort)(substitute.Length * 2);
            *(ushort*)(p + 12) = (ushort)substituteBytes;
            *(ushort*)(p + 14) = (ushort)(target.Length * 2);
            Encoding.Unicode.GetBytes(substitute).CopyTo(buffer, 16);
            Encoding.Unicode.GetBytes(target).CopyTo(buffer, 16 + substituteBytes);
            if (!DeviceIoControl(handle, FsctlSetReparsePoint, p, (uint)buffer.Length, null, 0, out _, IntPtr.Zero))
            {
                throw new IOException($"Cannot create junction '{path}': error {Marshal.GetLastPInvokeError()}.");
            }
        }
    }

    /// <summary>
    /// Fallback removal of a sandbox tree that never passes a reparse point (S-17, BUG-003-04): a link (any tag) loses only its
    /// own ReadOnly and is removed as a link; only real directories are listed (non-recursively) and descended.
    /// </summary>
    public static void RemoveTreeNoFollow(string path)
    {
        if (GetAttributes(path) is not { } attributes)
        {
            return;
        }

        var raw = Extended(path);
        if (!attributes.HasFlag(FileAttributes.ReparsePoint) && attributes.HasFlag(FileAttributes.Directory))
        {
            var children = Directory.EnumerateFileSystemEntries(raw, "*", new EnumerationOptions
            {
                RecurseSubdirectories = false,
                AttributesToSkip = 0,
                IgnoreInaccessible = false,
            }).ToList();
            foreach (var child in children)
            {
                RemoveTreeNoFollow(child);
            }
        }

        if (attributes.HasFlag(FileAttributes.ReadOnly))
        {
            SetAttributes(path, attributes & ~(FileAttributes.ReadOnly | FileAttributes.Directory | FileAttributes.ReparsePoint));
        }

        // RemoveDirectoryW / DeleteFileW on a link remove the link itself, never its target.
        if (attributes.HasFlag(FileAttributes.Directory))
        {
            Directory.Delete(raw, recursive: false);
        }
        else
        {
            File.Delete(raw);
        }
    }

    /// <summary>
    /// Fallback removal of an HKCU sandbox key tree that never follows a registry link (S-17, BUG-003-04): every key is opened
    /// relative to its parent handle with REG_OPTION_OPEN_LINK; a link key is deleted as itself (NtDeleteKey), its target is
    /// never opened; ordinary keys are emptied bottom-up and deleted by handle.
    /// </summary>
    public static void DeleteRegistryTreeNoFollow(string subKey)
    {
        using var root = new SafeRegistryHandle(HkeyCurrentUser, ownsHandle: false);
        DeleteKeyNoFollow(root, subKey);
    }

    private static void DeleteKeyNoFollow(SafeRegistryHandle parent, string name)
    {
        const uint optionOpenLink = 0x8;
        const int access = 0x2_0019 | 0x1_0000 | 0x100; // KEY_READ | DELETE | KEY_WOW64_64KEY
        var error = RegOpenKeyEx(parent, name, optionOpenLink, access, out var key);
        using (key)
        {
            if (error == 2)
            {
                return;
            }

            if (error != 0)
            {
                throw new IOException($"Cannot open key '{name}': error {error}.");
            }

            uint type = 0;
            uint size = 0;
            var isLink = RegQueryValueEx(key, "SymbolicLinkValue", IntPtr.Zero, &type, null, &size) == 0 && type == 6;
            if (!isLink)
            {
                var children = new List<string>();
                var buffer = new char[256];
                for (uint index = 0; ; index++)
                {
                    var length = (uint)buffer.Length;
                    fixed (char* p = buffer)
                    {
                        var enumError = RegEnumKeyEx(key, index, p, &length, IntPtr.Zero, null, null, IntPtr.Zero);
                        if (enumError == 259)
                        {
                            break;
                        }

                        if (enumError != 0)
                        {
                            throw new IOException($"Cannot list key '{name}': error {enumError}.");
                        }
                    }

                    children.Add(new string(buffer, 0, (int)length));
                }

                foreach (var child in children)
                {
                    DeleteKeyNoFollow(key, child);
                }
            }

            var status = NtDeleteKey(key);
            if (status < 0)
            {
                throw new IOException($"Cannot delete key '{name}': NTSTATUS 0x{status:X8}.");
            }
        }
    }

    /// <summary>Attributes of the entry itself (a link is not followed).</summary>
    public static void SetAttributes(string path, FileAttributes attributes)
    {
        using var handle = Open(path, FileWriteAttributes | FileReadAttributes);
        var info = new byte[40];
        fixed (byte* p = info)
        {
            *(uint*)(p + 32) = attributes == 0 ? (uint)FileAttributes.Normal : (uint)attributes;
            if (!SetFileInformationByHandle(handle, 0, p, (uint)info.Length))
            {
                throw new IOException($"Cannot set attributes of '{path}': error {Marshal.GetLastPInvokeError()}.");
            }
        }
    }

    /// <summary>Attributes of the entry itself, or null if it does not exist.</summary>
    public static FileAttributes? GetAttributes(string path)
    {
        var attributes = GetFileAttributes(Extended(path));
        return attributes == InvalidFileAttributes ? null : (FileAttributes)attributes;
    }

    public static string? ShortName(string path)
    {
        var data = new byte[592];
        fixed (byte* p = data)
        {
            var find = FindFirstFile(Extended(path), p);
            if (find == new IntPtr(-1))
            {
                throw new IOException($"Cannot find '{path}': error {Marshal.GetLastPInvokeError()}.");
            }

            FindClose(find);
            var alternate = new string((char*)(p + 44 + 520));
            return alternate.Length == 0 ? null : alternate;
        }
    }

    /// <returns>Null on success, otherwise the reason.</returns>
    public static string? EnableCaseSensitivity(string path)
    {
        using var handle = Open(path, FileWriteAttributes | FileReadAttributes);
        uint flags = 1;
        return SetFileInformationByHandle(handle, 23, &flags, 4)
            ? null
            : $"The OS refused the per-directory case-sensitivity flag (error {Marshal.GetLastPInvokeError()}).";
    }

    public static bool DefineDriveAlias(string device, string target) => DefineDosDevice(0, device, target);

    public static bool RemoveDriveAlias(string device, string target) => DefineDosDevice(2 | 4, device, target);

    public static bool IsDosDeviceDefined(string device)
    {
        var buffer = new char[1024];
        fixed (char* p = buffer)
        {
            return QueryDosDevice(device, p, (uint)buffer.Length) != 0;
        }
    }

    public static void SetProcessVariable(string name, string? value)
    {
        if (!SetEnvironmentVariable(name, value))
        {
            throw new InvalidOperationException($"Cannot set variable '{name}': error {Marshal.GetLastPInvokeError()}.");
        }
    }

    /// <summary>HKCU\linkSubKey as a REG_LINK to rawTarget ("\REGISTRY\USER\&lt;SID&gt;\...").</summary>
    public static void CreateRegistryLink(string linkSubKey, string rawTarget)
    {
        using var root = new SafeRegistryHandle(HkeyCurrentUser, ownsHandle: false);
        var error = RegCreateKeyEx(root, linkSubKey, 0, null, 2, 0x2_0006 | 0x20, IntPtr.Zero, out var link, out _);
        using (link)
        {
            if (error != 0)
            {
                throw new IOException($"Cannot create registry link '{linkSubKey}': error {error}.");
            }

            var bytes = Encoding.Unicode.GetBytes(rawTarget);
            fixed (byte* p = bytes)
            {
                error = RegSetValueEx(link, "SymbolicLinkValue", 0, 6, p, (uint)bytes.Length);
            }

            if (error != 0)
            {
                throw new IOException($"Cannot set registry link target '{linkSubKey}': error {error}.");
            }
        }
    }

    /// <summary>Writes a value with any type code and raw bytes into an existing HKCU key.</summary>
    public static void SetRawValue(string subKey, string name, uint type, byte[] data)
    {
        using var root = new SafeRegistryHandle(HkeyCurrentUser, ownsHandle: false);
        var error = RegOpenKeyEx(root, subKey, 0, 0x2, out var key);
        using (key)
        {
            if (error != 0)
            {
                throw new IOException($"Cannot open '{subKey}': error {error}.");
            }

            fixed (byte* p = data)
            {
                error = RegSetValueEx(key, name, 0, type, p, (uint)data.Length);
            }

            if (error != 0)
            {
                throw new IOException($"Cannot write '{subKey}\\{name}': error {error}.");
            }
        }
    }

    private static SafeFileHandle Open(string path, uint access)
    {
        var handle = CreateFile(Extended(path), access, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new IOException($"Cannot open '{path}': error {error}.");
        }

        return handle;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll", EntryPoint = "DeviceIoControl", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle device, uint code, void* input, uint inputSize, void* output, uint outputSize, out uint returned, IntPtr overlapped);

    [LibraryImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, void* buffer, uint size);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileAttributesW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetFileAttributes(string name);

    [LibraryImport("kernel32.dll", EntryPoint = "FindFirstFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr FindFirstFile(string name, byte* data);

    [LibraryImport("kernel32.dll", EntryPoint = "FindClose")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindClose(IntPtr find);

    [LibraryImport("kernel32.dll", EntryPoint = "DefineDosDeviceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DefineDosDevice(uint flags, string device, string? target);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint QueryDosDevice(string device, char* target, uint max);

    [LibraryImport("kernel32.dll", EntryPoint = "SetEnvironmentVariableW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetEnvironmentVariable(string name, string? value);

    [LibraryImport("advapi32.dll", EntryPoint = "RegCreateKeyExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegCreateKeyEx(SafeRegistryHandle key, string subKey, uint reserved, string? className, uint options, int desired, IntPtr security, out SafeRegistryHandle result, out uint disposition);

    [LibraryImport("advapi32.dll", EntryPoint = "RegOpenKeyExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegOpenKeyEx(SafeRegistryHandle key, string subKey, uint options, int desired, out SafeRegistryHandle result);

    [LibraryImport("advapi32.dll", EntryPoint = "RegQueryValueExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegQueryValueEx(SafeRegistryHandle key, string name, IntPtr reserved, uint* type, byte* data, uint* size);

    [LibraryImport("advapi32.dll", EntryPoint = "RegEnumKeyExW")]
    private static partial int RegEnumKeyEx(SafeRegistryHandle key, uint index, char* name, uint* nameLength, IntPtr reserved, char* className, uint* classLength, IntPtr lastWriteTime);

    [LibraryImport("ntdll.dll", EntryPoint = "NtDeleteKey")]
    private static partial int NtDeleteKey(SafeRegistryHandle key);

    [LibraryImport("advapi32.dll", EntryPoint = "RegSetValueExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegSetValueEx(SafeRegistryHandle key, string name, uint reserved, uint type, byte* data, uint size);
}
