using Microsoft.Extensions.DependencyInjection;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Environment;
using Uninstaller.Platform.FileSystem;
using Uninstaller.Platform.Registry;

namespace Uninstaller.App.Tests;

/// <summary>F-003 AC-17: the composition root resolves the real Platform implementations as singletons.</summary>
public sealed class PlatformRegistrationTests
{
    [Fact]
    public void CompositionRoot_ResolvesRealPlatformImplementations()
    {
        using var services = CompositionRoot.BuildServiceProvider();

        Assert.IsType<WindowsRegistry>(services.GetRequiredService<IRegistry>());
        Assert.IsType<WindowsFileSystem>(services.GetRequiredService<IFileSystem>());
        Assert.IsType<WindowsSystemEnvironment>(services.GetRequiredService<ISystemEnvironment>());
        Assert.Same(services.GetRequiredService<IRegistry>(), services.GetRequiredService<IRegistry>());
        Assert.Same(services.GetRequiredService<IFileSystem>(), services.GetRequiredService<IFileSystem>());
        Assert.Same(services.GetRequiredService<ISystemEnvironment>(), services.GetRequiredService<ISystemEnvironment>());
    }
}
