using System.Windows;

namespace Uninstaller.App.Shell;

/// <summary>Brings the running window to the front on a second launch (F-086 FR-16).</summary>
internal static class WindowActivation
{
    public static void Bring(Window? window)
    {
        if (window is null)
        {
            return;
        }

        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Show();
        window.Activate();
    }
}
