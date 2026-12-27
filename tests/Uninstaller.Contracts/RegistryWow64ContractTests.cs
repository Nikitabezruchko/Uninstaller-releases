using Uninstaller.Core.Abstractions;

namespace Uninstaller.Contracts;

/// <summary>
/// F-003 FR-2, FR-25, AC-2, AC-27, AC-28: read-only probes of the WOW64 layout. Real: the machine's HKLM (nothing is changed).
/// Fake: the same layout prepared by the world — so the fake maps the 32-bit view to the same physical keys as Windows.
/// </summary>
public abstract class RegistryWow64ContractTests(Func<IRegistryContractWorld> createWorld) : IDisposable
{
    private const RegistryHive Hklm = RegistryHive.LocalMachine;
    private const RegistryView R32 = RegistryView.Registry32;
    private const RegistryView R64 = RegistryView.Registry64;
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string AppPaths = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths";
    private const string Wow6432AppPaths = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths";

    private readonly IRegistryContractWorld _world = createWorld();

    private IRegistry Reg => _world.Registry;

    public void Dispose()
    {
        _world.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void Uninstall_32ViewIsWow6432Node_64ViewIsOwn()
    {
        _world.PrepareSystemProbes();

        var view32 = Reg.GetSubKeyNames(Hklm, R32, Uninstall);
        var wow = Reg.GetSubKeyNames(Hklm, R64, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall");
        var view64 = Reg.GetSubKeyNames(Hklm, R64, Uninstall);

        Assert.Equal(wow, view32);
        var only32 = wow.Except(view64, StringComparer.OrdinalIgnoreCase).ToList();
        var only64 = view64.Except(wow, StringComparer.OrdinalIgnoreCase).ToList();
        Assert.True(only32.Count > 0 || only64.Count > 0 || wow.Count == 0, "The views must be different keys, not a union.");
        Assert.All(only32, name => Assert.False(Reg.KeyExists(Hklm, R64, Uninstall + "\\" + name)));
    }

    [Fact]
    public void AppPaths_Wow6432NodeIsSystemLink_ReadsMatchTarget_ViewsEqual()
    {
        _world.PrepareSystemProbes();

        var info = Reg.GetKeyInfo(Hklm, R64, Wow6432AppPaths);
        var throughLink = Reg.GetSubKeyNames(Hklm, R64, Wow6432AppPaths);
        var target = Reg.GetSubKeyNames(Hklm, R64, AppPaths);

        Assert.Equal(RegistryLinkKind.System, info!.Link);
        Assert.Equal(@"\REGISTRY\MACHINE\" + AppPaths, info.LinkTarget, ignoreCase: true);
        Assert.Equal(target, throughLink);
        Assert.Equal(target, Reg.GetSubKeyNames(Hklm, R32, AppPaths));
        Assert.Equal(Reg.GetValueNames(Hklm, R64, AppPaths), Reg.GetValueNames(Hklm, R32, AppPaths));
        if (target.Count > 0)
        {
            var first = target[0];
            Assert.Equal(
                Reg.GetValueNames(Hklm, R64, AppPaths + "\\" + first),
                Reg.GetValueNames(Hklm, R64, Wow6432AppPaths + "\\" + first));
            Assert.Equal(Reg.GetValue(Hklm, R64, AppPaths + "\\" + first, ""), Reg.GetValue(Hklm, R32, AppPaths + "\\" + first, ""));
        }
    }

    [Fact]
    public void Classes_RedirectedKeysGoToWow6432Node_OthersShared()
    {
        _world.PrepareSystemProbes();
        var checkedKeys = 0;

        foreach (var key in RegistryViewMapping.RedirectedClassesKeys)
        {
            var redirected = @"SOFTWARE\Classes\Wow6432Node\" + key;
            if (!Reg.KeyExists(Hklm, R64, redirected))
            {
                continue;
            }

            Assert.Equal(Reg.GetSubKeyNames(Hklm, R64, redirected), Reg.GetSubKeyNames(Hklm, R32, @"SOFTWARE\Classes\" + key));
            Assert.Equal(Reg.GetValueNames(Hklm, R64, redirected), Reg.GetValueNames(Hklm, R32, @"SOFTWARE\Classes\" + key));
            checkedKeys++;
        }

        Assert.Equal(Reg.GetSubKeyNames(Hklm, R64, @"SOFTWARE\Classes\.txt"), Reg.GetSubKeyNames(Hklm, R32, @"SOFTWARE\Classes\.txt"));
        Assert.Equal(Reg.GetValue(Hklm, R64, @"SOFTWARE\Classes\.txt", ""), Reg.GetValue(Hklm, R32, @"SOFTWARE\Classes\.txt", ""));
        Assert.Equal(Reg.GetSubKeyNames(Hklm, R64, @"SOFTWARE\Classes"), Reg.GetSubKeyNames(Hklm, R32, @"SOFTWARE\WOW6432Node\Classes"));
        Assert.NotEqual(0, checkedKeys);
    }
}
