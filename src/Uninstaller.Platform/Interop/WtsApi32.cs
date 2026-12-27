using System.Runtime.InteropServices;

namespace Uninstaller.Platform.Interop;

internal static partial class WtsApi32
{
    internal enum InfoClass
    {
        UserName = 5,
        DomainName = 7,
    }

    [LibraryImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Query(nint server, int sessionId, InfoClass info, out nint buffer, out uint bytes);

    [LibraryImport("wtsapi32.dll")]
    private static partial void WTSFreeMemory(nint buffer);

    internal static string? Read(int sessionId, InfoClass info)
    {
        if (!Query(0, sessionId, info, out var buffer, out var bytes))
        {
            return null;
        }

        try
        {
            return bytes > sizeof(char) ? Marshal.PtrToStringUni(buffer) : null;
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }
}
