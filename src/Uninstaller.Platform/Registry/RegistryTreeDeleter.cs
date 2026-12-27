using Microsoft.Win32.SafeHandles;
using Uninstaller.Platform.Errors;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.Registry;

/// <summary>
/// Deletes a key tree bottom-up by handles (FR-24): every subkey is opened relative to its parent with REG_OPTION_OPEN_LINK; a
/// link key (any kind) is deleted as itself without descending, so its target is never touched. Stops at the first error
/// (the deletion is not atomic — the contract allows a partially deleted tree).
/// </summary>
internal static class RegistryTreeDeleter
{
    public const int Access = Native.KeyDelete | Native.KeyEnumerateSubKeys | Native.KeyQueryValue;

    /// <summary>Deletes the subtree of <paramref name="key"/> and the key itself. The key must not be a link.</summary>
    public static void DeleteTree(SafeRegistryHandle key, string display)
    {
        foreach (var name in RegistryHandles.SubKeyNames(key, display))
        {
            var childDisplay = display + @"\" + name;
            var error = Advapi32.RegOpenKeyEx(key, name, Native.RegOptionOpenLink, Access | Native.KeyWow64_64Key, out var child);
            using (child)
            {
                if (error == Win32Error.FileNotFound)
                {
                    continue;
                }

                if (error != Win32Error.Success)
                {
                    throw NativeErrorMapper.Win32Exception(error, childDisplay);
                }

                if (RegistryHandles.ReadLinkTarget(child, childDisplay) is not null)
                {
                    RegistryHandles.DeleteByHandle(child, childDisplay);
                }
                else
                {
                    DeleteTree(child, childDisplay);
                }
            }
        }

        RegistryHandles.DeleteByHandle(key, display);
    }
}
