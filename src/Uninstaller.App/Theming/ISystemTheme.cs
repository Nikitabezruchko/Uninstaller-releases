namespace Uninstaller.App.Theming;

/// <summary>The "apps" color mode of Windows (F-015 FR-2, FR-5). Read-only.</summary>
public interface ISystemTheme
{
    /// <summary>True: light apps theme, false: dark, null: the value cannot be read.</summary>
    bool? AppsUseLightTheme();

    /// <summary>The Windows color mode may have changed. Raised on a background thread.</summary>
    event EventHandler? Changed;
}
