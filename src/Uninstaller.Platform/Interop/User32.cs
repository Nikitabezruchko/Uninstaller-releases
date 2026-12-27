using System.Runtime.InteropServices;

namespace Uninstaller.Platform.Interop;

/// <summary>user32 imports.</summary>
internal static partial class User32
{
    /// <summary>ASFW_ANY: any process may set the foreground window.</summary>
    public const uint AllowAnyProcess = unchecked((uint)-1);

    [LibraryImport("user32.dll", EntryPoint = "AllowSetForegroundWindow", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AllowSetForegroundWindow(uint processId);
}
