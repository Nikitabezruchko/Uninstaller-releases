using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Services;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Platform.IntegrationTests.Services;

/// <summary>F-032: READ-ONLY queries of the real Service Control Manager (nothing is started, changed or removed, S-17).</summary>
public sealed class WindowsServiceManagerTests
{
    [Theory]
    [InlineData(0x10u, ServiceKind.OwnProcess)]
    [InlineData(0x110u, ServiceKind.OwnProcess)]
    [InlineData(0x50u, ServiceKind.OwnProcess)]
    [InlineData(0x20u, ServiceKind.SharedProcess)]
    [InlineData(0x60u, ServiceKind.SharedProcess)]
    [InlineData(0x1u, ServiceKind.Driver)]
    [InlineData(0x2u, ServiceKind.Driver)]
    public void KindOf_UsesTheTypeBitMask(uint type, ServiceKind expected) => Assert.Equal(expected, WindowsServiceManager.KindOf(type));

    [Fact]
    public async Task ListsServices_ReadsAConfiguration_AndAnUnknownNameIsNull()
    {
        var manager = new WindowsServiceManager(new Uninstaller.Platform.Registry.WindowsRegistry(new Uninstaller.Platform.Environment.WindowsSystemEnvironment()));

        var services = await manager.GetServicesAsync(CancellationToken.None);

        Assert.NotEmpty(services);
        Assert.Contains(services, s => s.Kind == ServiceKind.OwnProcess);
        var own = services.First(s => s.Kind == ServiceKind.OwnProcess);
        var configuration = await manager.GetConfigurationAsync(own.Name, CancellationToken.None);
        Assert.Equal(own.Name, configuration?.Name, ignoreCase: true);
        Assert.False(string.IsNullOrWhiteSpace(configuration?.BinaryPath));
        Assert.Null(await manager.GetConfigurationAsync("NoSuchService-" + Guid.NewGuid().ToString("N"), CancellationToken.None));
    }

    /// <summary>F-050 / R1-4: ONE pass reads many services, an unknown name is an empty entry (not an error), and the full details of a
    /// real service are READ only — nothing is stopped, deleted or created here (S-17; those calls run only in a VM, never in a unit test).</summary>
    [Fact]
    public async Task BatchRead_OneEntryPerName_AndDetailsOfARealServiceAreReadOnly()
    {
        var manager = new WindowsServiceManager(new Uninstaller.Platform.Registry.WindowsRegistry(new Uninstaller.Platform.Environment.WindowsSystemEnvironment()));
        var own = (await manager.GetServicesAsync(CancellationToken.None)).Where(s => s.Kind == ServiceKind.OwnProcess).Take(3).Select(s => s.Name).ToList();
        var missing = "NoSuchService-" + Guid.NewGuid().ToString("N");

        var reads = await manager.GetConfigurationsAsync([.. own, missing], CancellationToken.None);

        Assert.Equal(own.Count + 1, reads.Count);
        Assert.Null(reads[^1].Configuration);
        Assert.Null(reads[^1].Error);
        var details = await manager.GetDetailsAsync(own[0], CancellationToken.None);
        Assert.NotNull(details);
        Assert.Equal(ServiceKind.OwnProcess, details.Kind);
        Assert.False(string.IsNullOrWhiteSpace(details.BinaryPath));
        Assert.Null(await manager.GetDetailsAsync(missing, CancellationToken.None));
        Assert.Empty(await manager.GetDependentsAsync(missing, CancellationToken.None));
    }

    /// <summary>P-86: the registry key of a real service is found. When it was not, no service was ever removable.</summary>
    [Fact]
    public async Task RegistryKeysOfRealServices_AreRead()
    {
        var manager = new WindowsServiceManager(new Uninstaller.Platform.Registry.WindowsRegistry(new Uninstaller.Platform.Environment.WindowsSystemEnvironment()));
        var names = (await manager.GetServicesAsync(CancellationToken.None)).Where(s => s.Kind == ServiceKind.OwnProcess).Take(10).Select(s => s.Name);

        var details = await Task.WhenAll(names.Select(n => manager.GetDetailsAsync(n, CancellationToken.None)));

        Assert.NotEmpty(await manager.GetDependentsAsync("LanmanWorkstation", CancellationToken.None));
        Assert.True(details.Any(d => d is not null && !d.Unrestorable.Contains("Unreadable:Registry")), "No registry key of a real service could be read.");
    }

    /// <summary>S-12: the key goes with the service, so whatever the copy does not hold keeps the service. The key is the one of the control set in use.</summary>
    [Fact]
    public void WhatTheCopyDoesNotHold_IsNamed()
    {
        const string key = @"SYSTEM\ControlSet001\Services\Zorbix";
        var registry = new FakeRegistry().AddControlSet()
            .AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, key, "ImagePath", RegistryValue.String(@"C:\Zorbix\svc.exe"))
            .AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, key + @"\Security");

        Assert.Empty(MissingInTheCopy(registry));

        registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, key, "Environment", RegistryValue.String("A=1"))
            .AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, key, "Tag", RegistryValue.DWord(4))
            .AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, key + @"\Parameters");
        Assert.Equal(["RegistryValue:Environment", "RegistryValue:Tag", "RegistrySubKey:Parameters"], MissingInTheCopy(registry));
    }

    [Fact]
    public void KeyIsMissing_OrTheControlSetIsNotKnown_TheCopyIsNotComplete()
    {
        Assert.Equal(["Unreadable:Registry"], MissingInTheCopy(new FakeRegistry().AddControlSet()));
        Assert.Equal(["Unreadable:Registry"], MissingInTheCopy(new FakeRegistry()
            .AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, @"SYSTEM\ControlSet001\Services\Zorbix")));
    }

    /// <summary>P-87: while somebody holds a handle of a deleted service, this value is the only sign of it: the service itself is still read as usual.</summary>
    [Fact]
    public void DeletedButHeldBySomebody_IsMarked()
    {
        const string key = @"SYSTEM\ControlSet001\Services\Zorbix";
        var registry = new FakeRegistry().AddControlSet()
            .AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, key, "ImagePath", RegistryValue.String(@"C:\Zorbix\svc.exe"));
        Assert.False(WindowsServiceManager.CheckRegistryKey(registry, "Zorbix", []));

        registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, key, "DeleteFlag", RegistryValue.DWord(1));
        Assert.True(WindowsServiceManager.CheckRegistryKey(registry, "Zorbix", []));
    }

    private static List<string> MissingInTheCopy(FakeRegistry registry)
    {
        var bad = new List<string>();
        Assert.False(WindowsServiceManager.CheckRegistryKey(registry, "Zorbix", bad));
        return bad;
    }
}
