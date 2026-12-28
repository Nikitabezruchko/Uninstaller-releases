using Microsoft.Extensions.DependencyInjection;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Environment;
using Uninstaller.Platform.FileSystem;
using Uninstaller.Platform.Firewall;
using Uninstaller.Platform.Icons;
using Uninstaller.Platform.Monitoring;
using Uninstaller.Platform.Msi;
using Uninstaller.Platform.Packages;
using Uninstaller.Platform.Registry;
using Uninstaller.Platform.Reports;
using Uninstaller.Platform.Services;
using Uninstaller.Platform.Shell;
using Uninstaller.Platform.Tasks;
using Uninstaller.Platform.Updates;

namespace Uninstaller.Platform;

/// <summary>Registration of Platform services in the App composition root.</summary>
public static class PlatformServiceCollectionExtensions
{
    /// <summary>Registers the real system abstractions as singletons: ISystemEnvironment, IRegistry, IFileSystem (F-003 FR-11).</summary>
    public static IServiceCollection AddPlatform(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<ISystemEnvironment, WindowsSystemEnvironment>();
        services.AddSingleton<IRegistry, WindowsRegistry>();
        services.AddSingleton<IUserRegistries, WindowsUserRegistries>(); // F-093: read-only
        services.AddSingleton<IFileSystem, WindowsFileSystem>();
        services.AddSingleton<IDiskSpace, WindowsDiskSpace>();
        services.AddSingleton<IWindowsFeatures, Features.WindowsOptionalFeatures>(); // F-092: read-only
        services.AddSingleton<IFileSignatureReader, WindowsFileSignatureReader>();
        services.AddSingleton<IShellLauncher, WindowsShellLauncher>(); // F-086 (F-025 extends the interface)
        services.AddSingleton<ISystemChangeMonitor, WindowsSystemChangeMonitor>(); // F-026: notifications only, read-only
        services.AddSingleton<IMsiInstaller, WindowsMsiInstaller>(); // F-018: read-only
        services.AddSingleton<IPackageManager, WindowsPackageManager>(); // F-019: read-only
        services.AddSingleton<IPackageRemover, WindowsPackageRemover>(); // F-046: removal for the process user only
        services.AddSingleton<IIconExtractor, WindowsIconExtractor>(); // F-021: read-only, runs no code
        services.AddSingleton<IServiceManager, WindowsServiceManager>(); // F-032: read-only (F-050 extends the interface)
        services.AddSingleton<ITaskScheduler, WindowsTaskScheduler>(); // F-033 read; F-051 deletes ONE task / creates ONE task (only from TaskQuarantine / TaskRestore)
        services.AddSingleton<IFirewall, WindowsFirewall>(); // F-037: read-only (F-052 extends the interface)
        services.AddSingleton<IPendingFileRenames, WindowsPendingFileRenames>(); // F-053 / ADR-014: the one delayed-rename request (only from PendingRebootQuarantine)
        services.AddSingleton<IUpdateTransport, HttpUpdateTransport>(); // F-081: one GET, redirects are checked by Core
        services.AddSingleton<IUpdateFiles, WindowsUpdateFiles>(); // F-081: create-new / pinned read of the own package
        services.AddSingleton<IReportTransport, HttpReportTransport>(); // F-094: one POST, only on "Send"
        services.AddSingleton<IReportFiles, WindowsReportFiles>(); // F-094: the user's screenshot, the saved ZIP
        return services;
    }
}
