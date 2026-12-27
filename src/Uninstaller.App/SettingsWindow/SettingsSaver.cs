using Microsoft.Extensions.Logging;
using Uninstaller.App.Localization;
using Uninstaller.Core.Settings;

namespace Uninstaller.App.SettingsWindow;

/// <summary>
/// F-062 FR-7: one <see cref="ISettingsStore.UpdateAsync"/> call, its result turned into a message. The change is applied to the
/// snapshot under the store's lock, so it cannot roll back a concurrent save. Never throws: a contract exception (a value out of range,
/// before the first load) is logged and shown as "could not save", never as a success.
/// </summary>
public sealed class SettingsSaver(ISettingsStore store, IOperationActivity operations, ILocalizer l, ILogger<SettingsSaver>? log = null)
{
    /// <summary>The end of the queue of writes; the application waits for it on exit. Never faults.</summary>
    public Task LastWrite { get; private set; } = Task.CompletedTask;

    /// <summary>Queues a write: one at a time, in the order of the calls, none of them needs the caller's thread to go on (UI thread only).</summary>
    public Task<SaveOutcome> SaveAsync(Func<AppSettings, AppSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var write = WriteAsync(LastWrite, change);
        LastWrite = write;
        return write;
    }

    private async Task<SaveOutcome> WriteAsync(Task previous, Func<AppSettings, AppSettings> change)
    {
        await previous.ConfigureAwait(false);
        try
        {
            var current = store.Current;
            var next = change(current);
            if (next == current)
            {
                return new SaveOutcome(SettingsSaveStatus.Unchanged);
            }

            // Last moment before the write: an operation may have started since the window was opened (FR-8).
            if (!SameFolder(next.QuarantineFolder, current.QuarantineFolder) && operations.IsOperationRunning)
            {
                return new SaveOutcome(SettingsSaveStatus.OperationRunning, l["Settings.Folder.OperationRunning"]);
            }

            var result = await store.UpdateAsync(change).ConfigureAwait(false);
            return result switch
            {
                SettingsSaveResult.Saved => new SaveOutcome(SettingsSaveStatus.Saved),
                SettingsSaveResult.InvalidQuarantineFolder => Failed("Settings.Save.InvalidFolder"),
                SettingsSaveResult.DataDirectoryUnusable => Failed("Settings.Save.DataDirectory"),
                SettingsSaveResult.WriteFailed => Failed("Settings.Save.WriteFailed"),
                SettingsSaveResult.TempFileBlocked => Failed("Settings.Save.TempBlocked"),
                _ => Failed("Settings.Save.Failed"),
            };
        }
        catch (Exception e)
        {
            log?.LogError(e, "The settings could not be saved.");
            return Failed("Settings.Save.Failed");
        }
    }

    /// <summary>Same folder for the window's purposes: ignoring case and one trailing separator (F-004 FR-9).</summary>
    internal static bool SameFolder(string? a, string? b) =>
        string.Equals(Canonical(a), Canonical(b), StringComparison.OrdinalIgnoreCase);

    internal static string Canonical(string? path)
    {
        var value = (path ?? string.Empty).Trim();
        return value.Length > 3 && value.EndsWith('\\') ? value[..^1] : value;
    }

    private SaveOutcome Failed(string key) => new(SettingsSaveStatus.Failed, l[key]);
}
