using Microsoft.Extensions.DependencyInjection;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Shell;

namespace Uninstaller.App.Startup;

/// <summary>
/// The first thing a process does (F-086 FR-15): decide whether it is the only instance. Only the first one builds the container,
/// so a second process never creates the window, settings, journal or quarantine (AC-19).
/// </summary>
public sealed class StartupCoordinator(ISingleInstance instance, IStartupMessages messages)
{
    /// <summary>The path of "--uninstall &lt;path&gt;" (exactly these two arguments); otherwise null.</summary>
    public static string? OpenPath(string[] args) => args is ["--uninstall", var path] ? path : null;

    /// <summary>The container of the first instance; null — this process must exit with code 0. A second instance passes
    /// <paramref name="openPath"/> to the running one (F-078 FR-3); only its length is checked here.</summary>
    public ServiceProvider? Start(Func<ServiceProvider> build, string? openPath = null)
    {
        ArgumentNullException.ThrowIfNull(build);
        switch (instance.Acquire())
        {
            case SingleInstanceState.First:
                return build();
            case SingleInstanceState.RunningInOtherSession:
                messages.ShowLaunchBlocked();
                return null;
            default:
                // the first instance of this session was woken up
                if (openPath is { Length: > 0 and <= OpenRequest.MaxLength } && !instance.TrySendOpenRequest(openPath))
                {
                    messages.ShowRequestNotSent();
                }

                return null;
        }
    }
}
