using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Uninstaller.App.Shell;

/// <summary>Flashes the taskbar button of a minimized window when a dialog arrives (F-014 edge case); never restores it or takes focus.</summary>
internal static class WindowAttention
{
    public static void FlashIfMinimized(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (window.WindowState != WindowState.Minimized)
        {
            return;
        }

        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        var info = new Native.FlashInfo
        {
            Size = Marshal.SizeOf<Native.FlashInfo>(),
            Window = handle,
            Flags = Native.FLASHW_TRAY | Native.FLASHW_TIMERNOFG,
            Count = 0,
        };
        Native.FlashWindowEx(ref info); // the result is irrelevant: this is only a hint
    }
}
