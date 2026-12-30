using System.Runtime.InteropServices;

namespace Uninstaller.Platform.Interop;

/// <summary>shell32 and kernel32 memory helpers for known folders and security descriptors.</summary>
internal static partial class Shell32
{
    [LibraryImport("shell32.dll", EntryPoint = "SHGetKnownFolderPath")]
    public static partial int SHGetKnownFolderPath(in Guid folderId, uint flags, IntPtr token, out IntPtr path);

    [LibraryImport("shell32.dll", EntryPoint = "ShellExecuteW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial IntPtr ShellExecute(IntPtr window, string operation, string file, string? parameters, string? directory, int show);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int SHParseDisplayName(string name, IntPtr bindContext, out IntPtr item, uint attributesIn, out uint attributesOut);

    [LibraryImport("shell32.dll")]
    public static partial int SHOpenFolderAndSelectItems(IntPtr folder, uint count, IntPtr items, uint flags);

    [LibraryImport("ole32.dll")]
    public static partial int CoInitializeEx(IntPtr reserved, uint flags);

    [LibraryImport("ole32.dll")]
    public static partial void CoUninitialize();

    [LibraryImport("kernel32.dll", EntryPoint = "LocalFree")]
    public static partial IntPtr LocalFree(IntPtr memory);
}
