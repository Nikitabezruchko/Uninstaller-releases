using Microsoft.Extensions.DependencyInjection;

namespace Uninstaller.App.Tests;

public sealed class CompositionRootTests
{
    [Fact]
    public void Build_ValidatesAllRegistrations_AndProvidesSystemTime()
    {
        // ValidateOnBuild checks every registration without creating the window, so no STA thread is needed.
        using var services = CompositionRoot.BuildServiceProvider();

        Assert.Same(TimeProvider.System, services.GetRequiredService<TimeProvider>());
    }

    /// <summary>P-03: the guard and the normalizer resolve as singletons; their constructors do no I/O.</summary>
    [Fact]
    public void SafetyGuard_IsResolvedAsSingleton()
    {
        using var services = CompositionRoot.BuildServiceProvider();

        Assert.Same(services.GetRequiredService<Core.Safety.SafetyGuard>(), services.GetRequiredService<Core.Safety.SafetyGuard>());
        Assert.Same(services.GetRequiredService<Core.Paths.PathNormalizer>(), services.GetRequiredService<Core.Paths.PathNormalizer>());
    }

    /// <summary>P-07 (R1-6): the catalog and its default source/classifier resolve from the container (no I/O in constructors).</summary>
    [Fact]
    public void ProgramCatalog_IsResolvedAsSingleton()
    {
        using var services = CompositionRoot.BuildServiceProvider();

        Assert.Same(services.GetRequiredService<Core.Programs.ProgramCatalog>(), services.GetRequiredService<Core.Programs.ProgramCatalog>());
        Assert.Equal(["chocolatey", "launcher:battlenet", "launcher:ea", "launcher:epic", "launcher:gog", "launcher:riot", "launcher:steam", "launcher:ubisoft", "registry", "scoop", "store"], services.GetServices<Core.Programs.IProgramSource>().Select(s => s.Id).Order()); 
        // ADR-011 p.3: enrichers run in registration order — MSI before the slow size calculation.
        Assert.Equal(["msi", "xbox", "games", "size"], services.GetServices<Core.Programs.IProgramEnricher>().Select(e => e.Id));
    }

    /// <summary>P-11: S-05 is a guard rule from DI (Evaluate and Recheck); ISafetyGuard is the one SafetyGuard; the pipeline resolves.</summary>
    [Fact]
    public void LeftoverSearch_ForeignRootRuleRegisteredGuardInterfaceIsTheSingleGuard()
    {
        using var services = CompositionRoot.BuildServiceProvider();

        Assert.Contains(services.GetServices<Core.Safety.ISafetyRule>(), r => r is Core.Safety.Rules.ForeignRootRule);
        Assert.Same(services.GetRequiredService<Core.Safety.SafetyGuard>(), services.GetRequiredService<Core.Safety.ISafetyGuard>());
        Assert.NotNull(services.GetRequiredService<Core.Anchors.AnchorService>());
        Assert.NotNull(services.GetRequiredService<Core.Scanning.LeftoverScanner>());
    }

    /// <summary>P-12: S-09 runs after S-05 in the guard; the file and registry leftover providers are registered.</summary>
    [Fact]
    public void LeftoverSearch_SharedFileRuleAfterForeignRootRuleAndBothProviders()
    {
        using var services = CompositionRoot.BuildServiceProvider();

        var rules = services.GetServices<Core.Safety.ISafetyRule>().ToList();
        var foreign = rules.FindIndex(r => r is Core.Safety.Rules.ForeignRootRule);
        var shared = rules.FindIndex(r => r is Core.Safety.Rules.SharedFileRule);
        Assert.True(foreign >= 0 && shared > foreign, $"ForeignRootRule at {foreign}, SharedFileRule at {shared}.");
        Assert.Equal(["anticheat", "associations", "files", "firewall", "registry", "registry-shared-values", "saves", "services", "shortcuts", "startup", "steam-emulators", "tasks"], services.GetServices<Core.Scanning.IFindingProvider>().Select(p => p.Id).Order());
    }

    /// <summary>P-19 (F-054): the workflow resolves; its thin interfaces are the same singletons; no pluggable step yet.</summary>
    [Fact]
    public void UninstallWorkflow_ResolvesOverTheSameAnchorServiceAndScanner()
    {
        using var services = CompositionRoot.BuildServiceProvider();

        Assert.Same(services.GetRequiredService<Core.Uninstall.UninstallWorkflow>(), services.GetRequiredService<Core.Uninstall.UninstallWorkflow>());
        Assert.Same(services.GetRequiredService<Core.Anchors.AnchorService>(), services.GetRequiredService<Core.Anchors.IAnchorService>());
        Assert.Same(services.GetRequiredService<Core.Scanning.LeftoverScanner>(), services.GetRequiredService<Core.Scanning.ILeftoverScanner>());
        Assert.IsType<Core.Uninstall.ProgramCatalogRefresh>(services.GetRequiredService<Core.Uninstall.ICatalogRefresh>());
        Assert.IsType<Core.Uninstall.CloseProcessesStep>(services.GetServices<Core.Uninstall.IUninstallStep>().First());
    }

    /// <summary>F-069: the games step runs after the processes, before the launcher's uninstaller; the workflow has the library planner.</summary>
    [Fact]
    public void UninstallWorkflow_HasTheLibraryPlannerAndTheGamesStepInOrder()
    {
        using var services = CompositionRoot.BuildServiceProvider();

        Assert.Equal(["closeProcesses", "games"], services.GetServices<Core.Uninstall.IUninstallStep>().Select(s => s.Id));
        Assert.IsType<Core.Launchers.LauncherLibraryPlanner>(services.GetRequiredService<Core.Uninstall.IAdditionalTargetPlanner>());
        var workflow = services.GetRequiredService<Core.Uninstall.UninstallWorkflow>();
        var planner = typeof(Core.Uninstall.UninstallWorkflow)
            .GetProperty("Library", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(workflow);
        Assert.IsType<Core.Launchers.LauncherLibraryPlanner>(planner);
    }

    /// <summary>F-057 (P-10 review О-1/О-3): the button has exactly one handler, and a removal without the uninstaller has the guard that checks it.</summary>
    [Fact]
    public void RemoveButton_HasExactlyOneHandler_AndTheForcedGuardIsRegistered()
    {
        using var services = CompositionRoot.BuildServiceProvider();

        Assert.Single(services.GetServices<global::Uninstaller.App.Screens.Inspector.IRemoveActionHandler>());
        Assert.NotNull(services.GetRequiredService<Core.Uninstall.ForcedUninstallGuard>());
    }
}
