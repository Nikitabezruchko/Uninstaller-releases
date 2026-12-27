using System.Runtime.InteropServices;

namespace Uninstaller.Platform.Interop;

/// <summary>
/// ADR-014: the ONLY place in Platform with a delayed-rename import. It is the single exception of the F-003 FR-17 ban (listed in
/// AllowedNativeApiExceptions.txt as an API + this file). Exactly one declaration and one flag: DELAY_UNTIL_REBOOT. No replace-existing,
/// no copy-allowed, no immediate form: the request touches nothing now, Windows resolves the paths at boot.
/// </summary>
internal static partial class PendingFileRenameNative
{
    /// <summary>The only flag ever passed (0x4); private on purpose.</summary>
    private const uint DelayUntilReboot = 0x4;

    /// <summary>Win32 error of the request (0 = accepted). The flag is a private constant: there is no way to pass another one (ADR-014 p.2).</summary>
    public static int Request(string source, string slot)
    {
        if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(slot))
        {
            throw new ArgumentException("A delayed rename needs a source and a slot; a delete form is not supported.");
        }

        return MoveFileEx(source, slot, DelayUntilReboot) ? 0 : Marshal.GetLastPInvokeError();
    }

    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileEx(string existingFileName, string newFileName, uint flags);
}
