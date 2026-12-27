using Microsoft.Extensions.Logging;
using Uninstaller.App.Localization;
using Uninstaller.App.Services;
using Uninstaller.App.Startup;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Shell;
using Uninstaller.Platform.Instance;

namespace Uninstaller.App.Shell;

/// <summary>
/// F-078 FR-2: brings the keys of the context menu item in line with the setting — at startup and after every save (switch,
/// language). The only user of <see cref="ExplorerMenuRegistrar"/>. Nothing happens before <see cref="StartAsync"/> (S-17).
/// </summary>
public sealed class ExplorerMenuSync(
    ExplorerMenuRegistrar registrar,
    ISettingsStore settings,
    ILocalizer localizer,
    SessionAccountState account,
    IUiDispatcher ui,
    Func<string?> executablePath,
    ILogger<ExplorerMenuSync> log) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _started;

    /// <summary>UI thread, after the settings are loaded and the language is applied. Never faults.</summary>
    public Task StartAsync()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return Task.CompletedTask;
        }

        settings.Changed += OnSettingsChanged;
        return SyncAsync();
    }

    public void Dispose() => settings.Changed -= OnSettingsChanged;

    // Posted: the language of the same save is applied by an earlier subscriber through the same queue.
    private void OnSettingsChanged(object? sender, SettingsChangedEventArgs e) => ui.Post(() => _ = SyncAsync());

    private async Task SyncAsync()
    {
        try
        {
            var text = localizer["ExplorerMenu.Item"];
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!settings.Current.ExplorerMenuEnabled)
                {
                    await Task.Run(registrar.Remove).ConfigureAwait(false);
                    return;
                }

                var match = await account.Match.ConfigureAwait(false);
                if (match != SessionAccountMatch.Same || executablePath() is not { Length: > 0 } path)
                {
                    log.LogWarning("Explorer menu: not written, the account is {Match}.", match);
                    return;
                }

                await Task.Run(() => registrar.Apply(new ExplorerMenuSpec(path, text))).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (Exception e)
        {
            // Neither the startup nor saving the settings fails; the next start tries again.
            log.LogError(e, "Explorer menu: the keys could not be brought in line with the setting.");
        }
    }
}
