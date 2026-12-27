using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Diagnostics;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Storage;

namespace Uninstaller.App.Tests.Qa;

/// <summary>M-1 QA: P-06 safety-1 T-2 (S-17) and DI integration between packages.</summary>
public sealed class QaM1CompositionTests
{
    /// <summary>Building and resolving the I/O-free services must not start the real file logger (no ProgramData access).</summary>
    [Fact]
    public void RealContainer_ResolvingServices_DoesNotStartTheFileLogger_T2()
    {
        using var services = CompositionRoot.BuildServiceProvider();

        _ = services.GetRequiredService<ILoggerFactory>();
        _ = services.GetRequiredService<ISettingsStore>();
        _ = services.GetRequiredService<IJournal>();
        _ = services.GetRequiredService<DataDirectory>();
        _ = services.GetRequiredService<SafetyGuard>();
        _ = services.GetRequiredService<ILogDirectory>();

        Assert.Equal(DiagnosticLogStatus.NotStarted, services.GetRequiredService<FileLoggerProvider>().Status);
    }

    [Fact]
    public void RealContainer_SharesOneInstanceOfCrossPackageServices()
    {
        using var services = CompositionRoot.BuildServiceProvider();

        Assert.Same(services.GetRequiredService<FileLoggerProvider>(), services.GetServices<ILoggerProvider>().OfType<FileLoggerProvider>().Single());
        Assert.Same(services.GetRequiredService<DataDirectory>(), services.GetRequiredService<DataDirectory>());
        Assert.Same(services.GetRequiredService<ISettingsStore>(), services.GetRequiredService<ISettingsStore>());
        Assert.Same(services.GetRequiredService<IJournal>(), services.GetRequiredService<IJournal>());
        Assert.Same(services.GetRequiredService<ILogDirectory>(), services.GetRequiredService<ILogDirectory>());
    }

    [Fact]
    public void RealContainer_DisposeTwice_DoesNotThrow()
    {
        var services = CompositionRoot.BuildServiceProvider();
        _ = services.GetRequiredService<SafetyGuard>();

        services.Dispose();
        services.Dispose();
    }
}
