using Microsoft.Win32;

namespace Uninstaller.App.Theming;

/// <summary>Reads HKCU Personalize\AppsUseLightTheme (read only) and watches user preference changes while it has subscribers.</summary>
public sealed class WindowsSystemTheme : ISystemTheme
{
    private const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private readonly object _gate = new();
    private EventHandler? _changed;

    public event EventHandler? Changed
    {
        add
        {
            lock (_gate)
            {
                if (_changed is null)
                {
                    SystemEvents.UserPreferenceChanged += OnPreferenceChanged;
                }

                _changed += value;
            }
        }
        remove
        {
            lock (_gate)
            {
                _changed -= value;
                if (_changed is null)
                {
                    SystemEvents.UserPreferenceChanged -= OnPreferenceChanged;
                }
            }
        }
    }

    public bool? AppsUseLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: false);
            return key?.GetValue("AppsUseLightTheme") is int value ? value != 0 : null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
        {
            return null;
        }
    }

    private void OnPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)
        {
            EventHandler? handler;
            lock (_gate)
            {
                handler = _changed;
            }

            handler?.Invoke(this, EventArgs.Empty);
        }
    }
}
