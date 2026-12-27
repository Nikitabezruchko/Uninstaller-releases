using Uninstaller.Core.Settings;

namespace Uninstaller.App.Theming;

/// <summary>
/// Theme setting to screen (F-015): Dark/Light are fixed, System follows Windows. Settings and system events arrive on background
/// threads and are handed to <c>post</c> (the UI dispatcher); all state is touched there only. The theme is changed only when
/// the effective light/dark value differs from the shown one.
/// </summary>
public sealed class ThemeService : IDisposable
{
    private readonly ISettingsStore _settings;
    private readonly ISystemTheme _system;
    private readonly IThemeSurface _surface;
    private readonly Action<Action> _post;
    private AppTheme _mode = AppTheme.Dark;
    private bool _followingSystem;
    private bool _disposed;

    public ThemeService(ISettingsStore settings, ISystemTheme system, IThemeSurface surface, Action<Action> post)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(system);
        ArgumentNullException.ThrowIfNull(surface);
        ArgumentNullException.ThrowIfNull(post);
        _settings = settings;
        _system = system;
        _surface = surface;
        _post = post;
        _settings.Changed += OnSettingsChanged;
    }

    /// <summary>Light (true) or dark (false) as shown now; null before the first <see cref="Apply"/>.</summary>
    public bool? IsLight { get; private set; }

    /// <summary>The effective theme was put on screen: light (true) or dark. UI thread.</summary>
    public event Action<bool>? Shown;

    /// <summary>Applies the mode. UI thread; call before the main window is shown.</summary>
    public void Apply(AppTheme mode)
    {
        if (_disposed)
        {
            return;
        }

        _mode = mode;
        SetFollowing(mode == AppTheme.System);
        var light = mode switch
        {
            AppTheme.Light => true,
            AppTheme.System => _system.AppsUseLightTheme() ?? false,
            _ => false,
        };

        if (IsLight != light)
        {
            _surface.Show(light);
            IsLight = light;
            Shown?.Invoke(light);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _settings.Changed -= OnSettingsChanged;
        SetFollowing(false);
    }

    private void SetFollowing(bool follow)
    {
        if (follow == _followingSystem)
        {
            return;
        }

        _followingSystem = follow;
        if (follow)
        {
            _system.Changed += OnSystemChanged;
        }
        else
        {
            _system.Changed -= OnSystemChanged;
        }
    }

    private void OnSettingsChanged(object? sender, SettingsChangedEventArgs e)
    {
        if (e.Previous.Theme != e.Current.Theme)
        {
            var mode = e.Current.Theme;
            _post(() => Apply(mode));
        }
    }

    private void OnSystemChanged(object? sender, EventArgs e) => _post(() =>
    {
        if (_mode == AppTheme.System)
        {
            Apply(AppTheme.System);
        }
    });
}
