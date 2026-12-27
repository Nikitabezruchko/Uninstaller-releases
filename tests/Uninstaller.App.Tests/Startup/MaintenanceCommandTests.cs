using Microsoft.Extensions.Logging.Abstractions;
using Uninstaller.App.Startup;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Shell;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.App.Tests.Startup;

/// <summary>F-090 FR-8 (AC-6), SAFETY S-12/S-13: the service run of the uninstaller, on the fake registry only (S-17).</summary>
public sealed class MaintenanceCommandTests
{
    private const RegistryHive Cu = RegistryHive.CurrentUser;
    private const RegistryView R64 = RegistryView.Registry64;
    private const string ExeShell = @"Software\Classes\SystemFileAssociations\.exe\shell";
    private const string LnkShell = @"Software\Classes\SystemFileAssociations\.lnk\shell";
    private const string Verb = @"\Uninstaller.6F1D2C3A.Uninstall";

    private readonly FakeRegistry _registry = new();

    private int Run() => MaintenanceCommand.UnregisterShell(_registry, NullLogger<ExplorerMenuRegistrar>.Instance);

    [Fact]
    public void OnlyTheExactSingleArgument_IsTheServiceRun()
    {
        Assert.True(MaintenanceCommand.IsUnregisterShell(["--unregister-shell"]));
        Assert.False(MaintenanceCommand.IsUnregisterShell([]));
        Assert.False(MaintenanceCommand.IsUnregisterShell(["--Unregister-Shell"]));
        Assert.False(MaintenanceCommand.IsUnregisterShell(["--unregister-shell", "x"]));
        Assert.False(MaintenanceCommand.IsUnregisterShell(["--uninstall", "--unregister-shell"]));
    }

    [Fact]
    public void Unregister_DeletesTheTwoOwnKeys_NeighboursStay()
    {
        _registry.AddKey(Cu, R64, ExeShell + Verb + @"\command");
        _registry.AddKey(Cu, R64, LnkShell + Verb + @"\command");
        _registry.AddKey(Cu, R64, ExeShell + @"\Other");

        Assert.Equal(0, Run());

        Assert.False(_registry.KeyExists(Cu, R64, ExeShell + Verb));
        Assert.False(_registry.KeyExists(Cu, R64, LnkShell + Verb));
        Assert.True(_registry.KeyExists(Cu, R64, ExeShell + @"\Other"));
        Assert.True(_registry.KeyExists(Cu, R64, LnkShell));
    }

    [Fact]
    public void Unregister_ALinkOnTheWay_IsNotFollowed_AndTheRunFails()
    {
        _registry.AddKey(Cu, R64, @"Software\Elsewhere" + Verb);
        _registry.AddLink(Cu, R64, ExeShell, @"HKCU\Software\Elsewhere");

        Assert.Equal(1, Run());

        Assert.True(_registry.KeyExists(Cu, R64, @"Software\Elsewhere" + Verb));
        Assert.Equal(0, _registry.CallCount(FakeRegistryOperation.DeleteKeyTree));
    }
}
