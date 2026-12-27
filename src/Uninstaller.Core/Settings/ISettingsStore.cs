namespace Uninstaller.Core.Settings;

/// <summary>Settings storage (F-004): load, atomic save, change notification.</summary>
public interface ISettingsStore
{
    /// <summary>
    /// Snapshot without I/O. InvalidOperationException before the first LoadAsync completes: SafetyGuard must never see an
    /// empty "previous folders" list just because nothing was loaded.
    /// </summary>
    AppSettings Current { get; }

    /// <summary>Raised on a background thread, once per successful save, in save order.</summary>
    event EventHandler<SettingsChangedEventArgs>? Changed;

    /// <summary>Loads the settings (defaults where the file is missing or unusable). Never throws on I/O or bad content.</summary>
    Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>Validates and atomically saves the snapshot (off the calling thread); the list of previous quarantine folders is
    /// merged, never shortened.</summary>
    /// <exception cref="InvalidOperationException">Before the first load.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A numeric value outside its range or an undefined enum value.</exception>
    Task<SettingsSaveResult> SaveAsync(AppSettings settings, CancellationToken cancellationToken = default);

    /// <summary>Applies <paramref name="change"/> to the current snapshot and saves it; the real store does both under the lock
    /// of <see cref="SaveAsync"/>, so a concurrent save is not rolled back.</summary>
    Task<SettingsSaveResult> UpdateAsync(Func<AppSettings, AppSettings> change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        return SaveAsync(change(Current), cancellationToken);
    }
}

public sealed class SettingsChangedEventArgs(AppSettings previous, AppSettings current) : EventArgs
{
    public AppSettings Previous { get; } = previous;

    public AppSettings Current { get; } = current;
}

public enum SettingsSaveResult
{
    Saved,
    InvalidQuarantineFolder,
    DataDirectoryUnusable,
    WriteFailed,

    /// <summary>"settings.json.tmp" is a link or has several hard links: it is never written through and not deleted (P-13 §1).</summary>
    TempFileBlocked,
}
