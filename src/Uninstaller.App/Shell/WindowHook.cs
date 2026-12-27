using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Uninstaller.App.Controls;

namespace Uninstaller.App.Shell;

/// <summary>
/// Win32 behaviour of the frameless window (F-013 FR-3, FR-4), visual only:
/// the maximized rectangle is the monitor's work area (one pixel is left for an auto-hide taskbar);
/// on Windows 11 the maximize button answers WM_NCHITTEST with HTMAXBUTTON, which makes the system show Snap Layouts;
/// rounded outer corners from DWM. Nothing here touches data.
/// </summary>
internal sealed class WindowHook
{
    private const int Windows11Build = 22000;

    private readonly Window _window;
    private readonly FrameworkElement _maximizeButton;
    private bool _tracking;

    public WindowHook(Window window, FrameworkElement maximizeButton)
    {
        _window = window;
        _maximizeButton = maximizeButton;
    }

    private static bool IsWindows11 => Environment.OSVersion.Version.Build >= Windows11Build;

    /// <summary>Call from SourceInitialized.</summary>
    public void Attach()
    {
        var source = (HwndSource?)PresentationSource.FromVisual(_window);
        if (source is null)
        {
            return;
        }

        source.AddHook(WndProc);
        if (IsWindows11)
        {
            var round = Native.DWMWCP_ROUND;
            _ = Native.DwmSetWindowAttribute(source.Handle, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int)); // the result is ignored
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (message)
        {
            case Native.WM_GETMINMAXINFO:
                FitMaximizedToWorkArea(hwnd, lParam); // not marked handled: WPF fills in the minimum size
                break;
            case Native.WM_NCHITTEST when IsWindows11:
                var over = IsOverMaximizeButton(lParam);
                SetHover(over, hwnd);
                if (over)
                {
                    handled = true;
                    return (IntPtr)Native.HTMAXBUTTON;
                }

                break;
            case Native.WM_NCMOUSELEAVE:
                SetHover(false, hwnd);
                Frost.SetIsCaptionPressed(_maximizeButton, false);
                break;
            case Native.WM_NCLBUTTONDOWN when wParam.ToInt64() == Native.HTMAXBUTTON:
                Frost.SetIsCaptionPressed(_maximizeButton, true);
                handled = true;
                break;
            case Native.WM_NCLBUTTONUP when wParam.ToInt64() == Native.HTMAXBUTTON:
                Frost.SetIsCaptionPressed(_maximizeButton, false);
                if (_window.WindowState == WindowState.Maximized)
                {
                    SystemCommands.RestoreWindow(_window);
                }
                else
                {
                    SystemCommands.MaximizeWindow(_window);
                }

                handled = true;
                break;
        }

        return IntPtr.Zero;
    }

    private static void FitMaximizedToWorkArea(IntPtr hwnd, IntPtr lParam)
    {
        var monitor = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST);
        var info = new Native.MonitorInfo { Size = Marshal.SizeOf<Native.MonitorInfo>() };
        if (monitor == IntPtr.Zero || !Native.GetMonitorInfo(monitor, ref info))
        {
            return;
        }

        var minMax = Marshal.PtrToStructure<Native.MinMaxInfo>(lParam);
        var x = info.Work.Left - info.Monitor.Left;
        var y = info.Work.Top - info.Monitor.Top;
        var width = info.Work.Right - info.Work.Left;
        var height = info.Work.Bottom - info.Work.Top;

        // An auto-hide taskbar takes no work area; one pixel stays free at its edge so that it can be summoned (FR-4).
        var bar = new Native.AppBarData { Size = Marshal.SizeOf<Native.AppBarData>() };
        if (((int)Native.SHAppBarMessage(Native.ABM_GETSTATE, ref bar) & Native.ABS_AUTOHIDE) != 0
            && Native.SHAppBarMessage(Native.ABM_GETTASKBARPOS, ref bar) != UIntPtr.Zero
            && Intersects(bar.Bounds, info.Monitor))
        {
            switch ((int)bar.Edge)
            {
                case Native.ABE_LEFT:
                    x++;
                    width--;
                    break;
                case Native.ABE_TOP:
                    y++;
                    height--;
                    break;
                case Native.ABE_RIGHT:
                    width--;
                    break;
                case Native.ABE_BOTTOM:
                    height--;
                    break;
            }
        }

        minMax.MaxPosition = new Native.Point { X = x, Y = y };
        minMax.MaxSize = new Native.Point { X = width, Y = height };
        Marshal.StructureToPtr(minMax, lParam, fDeleteOld: false);
    }

    private static bool Intersects(Native.Rect a, Native.Rect b) =>
        a.Left < b.Right && a.Right > b.Left && a.Top < b.Bottom && a.Bottom > b.Top;

    private bool IsOverMaximizeButton(IntPtr lParam)
    {
        if (!_maximizeButton.IsVisible)
        {
            return false;
        }

        var value = lParam.ToInt64();
        var x = (short)(value & 0xFFFF);
        var y = (short)((value >> 16) & 0xFFFF);
        var dpi = VisualTreeHelper.GetDpi(_maximizeButton);
        var topLeft = _maximizeButton.PointToScreen(new Point(0, 0));
        var width = _maximizeButton.ActualWidth * dpi.DpiScaleX;
        var height = _maximizeButton.ActualHeight * dpi.DpiScaleY;
        return x >= topLeft.X && x < topLeft.X + width && y >= topLeft.Y && y < topLeft.Y + height;
    }

    private void SetHover(bool hover, IntPtr hwnd)
    {
        if (Frost.GetIsCaptionHover(_maximizeButton) == hover)
        {
            return;
        }

        Frost.SetIsCaptionHover(_maximizeButton, hover);
        if (hover && !_tracking)
        {
            // WM_NCMOUSELEAVE is sent only when asked for.
            var track = new Native.TrackMouseEventData
            {
                Size = Marshal.SizeOf<Native.TrackMouseEventData>(),
                Flags = Native.TME_LEAVE | Native.TME_NONCLIENT,
                Window = hwnd,
            };
            _tracking = Native.TrackMouseEvent(ref track);
        }
        else if (!hover)
        {
            _tracking = false;
        }
    }
}
