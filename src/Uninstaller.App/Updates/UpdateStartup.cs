using Microsoft.Extensions.Logging;
using Uninstaller.Core.Updates;

namespace Uninstaller.App.Updates;

/// <summary>F-081 FR-1, FR-5: after the window is shown — old packages are removed, then the automatic check. Inactive: nothing.</summary>
public sealed class UpdateStartup(UpdateConfig config, UpdateFolder folder, UpdateBannerViewModel banner, ILogger<UpdateStartup> log)
{
    public async Task RunAsync()
    {
        if (!config.IsActive)
        {
            return;
        }

        try
        {
            await Task.Run(() => folder.Clean());
            await banner.CheckAsync(manual: false);
        }
#pragma warning disable CA1031 // FR-7
        catch (Exception e)
#pragma warning restore CA1031
        {
            log.LogWarning(e, "The update check at startup failed.");
        }
    }
}
