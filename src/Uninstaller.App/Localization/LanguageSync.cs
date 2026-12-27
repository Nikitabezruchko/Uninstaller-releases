using Uninstaller.Core.Settings;

namespace Uninstaller.App.Localization;

/// <summary>
/// Applies a changed language setting to the localizer (F-006 FR-4). Settings are saved on a background thread, so the change
/// is handed to <paramref name="post"/> (the UI dispatcher in the app).
/// </summary>
public sealed class LanguageSync : IDisposable
{
    private readonly ISettingsStore _settings;
    private readonly LocalizationService _localization;
    private readonly Action<Action> _post;

    public LanguageSync(ISettingsStore settings, LocalizationService localization, Action<Action> post)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(localization);
        ArgumentNullException.ThrowIfNull(post);
        _settings = settings;
        _localization = localization;
        _post = post;
        _settings.Changed += OnChanged;
    }

    public void Dispose() => _settings.Changed -= OnChanged;

    private void OnChanged(object? sender, SettingsChangedEventArgs e)
    {
        if (e.Previous.Language != e.Current.Language)
        {
            var language = e.Current.Language;
            _post(() => _localization.Apply(language));
        }
    }
}
