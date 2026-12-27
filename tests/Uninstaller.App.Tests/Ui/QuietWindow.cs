using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Uninstaller.App.Tests.Ui;

/// <summary>
/// Keeps a window a test has to show out of the user's way (P-78): on a non-primary monitor, or past the right edge of
/// the desktop when there is none, and never taking the focus. Call before <see cref="Window.Show"/>.
/// </summary>
internal static class QuietWindow
{
    private const int ExtendedStyle = -20;
    private const int NoActivate = 0x08000000;
    private const uint NoSize = 0x1;
    private const uint NoZOrder = 0x4;
    private const uint NoActivatePosition = 0x10;
    private const uint PrimaryMonitor = 0x1;

    public static void Apply(Window window)
    {
        window.ShowActivated = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;

        // Subscribed after the window's own handler, so the position set here is the last one.
        window.SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(window).Handle;
            _ = SetWindowLong(handle, ExtendedStyle, GetWindowLong(handle, ExtendedStyle) | NoActivate);
            var (x, y) = Target();
            _ = SetWindowPos(handle, 0, x, y, 0, 0, NoSize | NoZOrder | NoActivatePosition);
        };
    }

    private static (int X, int Y) Target()
    {
        (int X, int Y)? other = null;
        var right = 0;
        _ = EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                right = Math.Max(right, info.Monitor.Right);
                if ((info.Flags & PrimaryMonitor) == 0)
                {
                    other ??= (info.Work.Left, info.Work.Top);
                }
            }

            return true;
        }, 0);

        return other ?? (right + 100, 0);
    }

    private delegate bool MonitorEnumProc(nint monitor, nint context, nint rect, nint data);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rectangle
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rectangle Monitor;
        public Rectangle Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(nint context, nint clip, MonitorEnumProc callback, nint data);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(nint window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(nint window, int index, int value);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}
