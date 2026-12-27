using Microsoft.Extensions.DependencyInjection;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Launchers;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.App.Tests;

/// <summary>M-6 QA: P-60 wiring. Types are only resolved, never started (S-17: no process is launched).</summary>
public sealed class QaM6CompositionTests
{
    [Fact]
    public void P60_RealUnelevatedLauncherIsRegistered_NotAStub_AndTheLauncherMethodIsFirst()
    {
        using var services = CompositionRoot.BuildServiceProvider();

        var launcher = Assert.Single(services.GetServices<IUnelevatedLauncher>());
        Assert.Equal("WindowsUnelevatedLauncher", launcher.GetType().Name);
        Assert.Equal("Uninstaller.Platform.Processes", launcher.GetType().Namespace);
        Assert.IsType<LauncherUninstallMethod>(services.GetServices<INativeUninstallMethod>().First());
        Assert.IsType<UninstallerCheckChain>(services.GetRequiredService<IUninstallerCheck>()); // the dialog and the guard ask the launcher method too
    }

    [Fact]
    public void P56_LauncherMethodAndTheLibraryPlannerShareOneHub()
    {
        using var services = CompositionRoot.BuildServiceProvider();

        Assert.Same(services.GetRequiredService<LauncherHub>(), services.GetRequiredService<LauncherHub>());
        Assert.Same(services.GetRequiredService<LauncherUninstallMethod>(), services.GetRequiredService<LauncherUninstallMethod>());
    }
}
