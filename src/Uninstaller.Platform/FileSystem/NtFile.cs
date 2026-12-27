using Microsoft.Win32.SafeHandles;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.FileSystem;

/// <summary>NtCreateFile relative to a directory handle (never by a full path string): the building block of FR-15/FR-16.</summary>
internal static unsafe class NtFile
{
    /// <summary>Opens or creates <paramref name="name"/> (one or more segments) relative to <paramref name="root"/>.</summary>
    /// <returns>NTSTATUS; on success <paramref name="handle"/> is set and <paramref name="created"/> tells FILE_CREATED.</returns>
    /// <param name="securityDescriptor">Security of a newly created object (OBJECT_ATTRIBUTES.SecurityDescriptor), or zero.</param>
    public static int Open(
        SafeFileHandle root,
        string name,
        uint access,
        uint share,
        uint disposition,
        uint options,
        uint objectAttributes,
        out SafeFileHandle? handle,
        out bool created,
        IntPtr securityDescriptor = default)
    {
        handle = null;
        created = false;
        var addedRef = false;
        try
        {
            root.DangerousAddRef(ref addedRef);
            fixed (char* buffer = name)
            {
                var unicode = new UnicodeString
                {
                    Length = checked((ushort)(name.Length * 2)),
                    MaximumLength = checked((ushort)(name.Length * 2)),
                    Buffer = (IntPtr)buffer,
                };
                var attributes = new ObjectAttributes
                {
                    Length = sizeof(ObjectAttributes),
                    RootDirectory = root.DangerousGetHandle(),
                    ObjectName = &unicode,
                    Attributes = objectAttributes,
                    SecurityDescriptor = securityDescriptor,
                };
                IoStatusBlock status;
                var result = Ntdll.NtCreateFile(
                    out var raw,
                    access | Native.Synchronize,
                    &attributes,
                    &status,
                    null,
                    0,
                    share,
                    disposition,
                    options | Native.FileSynchronousIoNonAlert,
                    null,
                    0);
                if (result >= 0)
                {
                    handle = new SafeFileHandle(raw, ownsHandle: true);
                    created = status.Information == Native.FileCreated;
                }

                return result;
            }
        }
        finally
        {
            if (addedRef)
            {
                root.DangerousRelease();
            }
        }
    }
}
