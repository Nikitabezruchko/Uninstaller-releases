using Uninstaller.Core.Abstractions;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Fakes;

/// <summary>F-002 safety-2, "missing safety tests": System links inside deleted trees and in front of Foreign links.</summary>
public sealed class FakeRegistryLinkSafetyTests
{
    private const RegistryHive Hklm = RegistryHive.LocalMachine;
    private const RegistryView R64 = RegistryView.Registry64;
    private const RegistryView R32 = RegistryView.Registry32;

    [Fact]
    public void DeleteKeyTree_SystemLinkInsideTree_LinkDeleted_Shared64BitKeyIntact()
    {
        var registry = new FakeRegistry()
            .AddValue(Hklm, R64, @"SOFTWARE\Vendor\Sub", "Keep", RegistryValue.String("64"))
            .AddKey(Hklm, R64, @"SOFTWARE\Vendor\Sub\Child")
            .AddKey(Hklm, R64, @"SOFTWARE\WOW6432Node\Vendor")
            .AddLink(Hklm, R64, @"SOFTWARE\WOW6432Node\Vendor\Sub", @"\REGISTRY\MACHINE\SOFTWARE\Vendor\Sub");
        Assert.Equal(RegistryLinkKind.System, registry.GetKeyInfo(Hklm, R64, @"SOFTWARE\WOW6432Node\Vendor\Sub")!.Link);

        registry.DeleteKeyTree(Hklm, R32, @"SOFTWARE\Vendor");

        Assert.False(registry.KeyExists(Hklm, R64, @"SOFTWARE\WOW6432Node\Vendor"));
        Assert.Equal(RegistryValue.String("64"), registry.GetValue(Hklm, R64, @"SOFTWARE\Vendor\Sub", "Keep"));
        Assert.True(registry.KeyExists(Hklm, R64, @"SOFTWARE\Vendor\Sub\Child"));
        Assert.Equal(@"HKLM\SOFTWARE\WOW6432Node\Vendor", Assert.Single(registry.Log.Removals).PhysicalTarget);
    }

    [Theory]
    [InlineData("KeyExists")]
    [InlineData("GetKeyInfo")]
    [InlineData("GetValue")]
    [InlineData("GetSubKeyNames")]
    [InlineData("CreateKey")]
    [InlineData("SetValue")]
    [InlineData("DeleteValue")]
    [InlineData("DeleteKeyTree")]
    public void ForeignLinkInSystemLinkTargetPath_LinkInPath_VictimIntact(string operation)
    {
        var registry = SystemLinkOntoForeignLink();
        const string key = @"SOFTWARE\WOW6432Node\X\Y";

        var error = Assert.Throws<SystemIoException>(() => Run(registry, operation, key));

        Assert.Equal(IoErrorKind.LinkInPath, error.Kind);
        AssertVictimIntact(registry);
        Assert.All(registry.Log.All, m => Assert.Null(m.PhysicalTarget));
    }

    [Theory]
    [InlineData("GetValue")]
    [InlineData("SetValue")]
    [InlineData("DeleteValue")]
    [InlineData("DeleteKeyTree")]
    public void SystemLinkOntoForeignLink_AsLastSegment_WrongEntryType_VictimIntact(string operation)
    {
        var registry = SystemLinkOntoForeignLink();

        var error = Assert.Throws<SystemIoException>(() => Run(registry, operation, @"SOFTWARE\WOW6432Node\X"));

        Assert.Equal(IoErrorKind.WrongEntryType, error.Kind);
        AssertVictimIntact(registry);
        Assert.True(registry.KeyExists(Hklm, R64, @"SOFTWARE\X"));
    }

    /// <summary>WOW6432Node\X is a System link to SOFTWARE\X, which itself is a Foreign link to another program's key.</summary>
    private static FakeRegistry SystemLinkOntoForeignLink() =>
        new FakeRegistry()
            .AddValue(Hklm, R64, @"SOFTWARE\Victim\Y", "v", RegistryValue.String("alive"))
            .AddLink(Hklm, R64, @"SOFTWARE\X", @"\REGISTRY\MACHINE\SOFTWARE\Victim")
            .AddLink(Hklm, R64, @"SOFTWARE\WOW6432Node\X", @"\REGISTRY\MACHINE\SOFTWARE\X");

    private static void AssertVictimIntact(FakeRegistry registry)
    {
        Assert.Equal(["v"], registry.GetValueNames(Hklm, R64, @"SOFTWARE\Victim\Y"));
        Assert.Equal(RegistryValue.String("alive"), registry.GetValue(Hklm, R64, @"SOFTWARE\Victim\Y", "v"));
    }

    private static void Run(IRegistry registry, string operation, string key)
    {
        switch (operation)
        {
            case "KeyExists": registry.KeyExists(Hklm, R64, key); break;
            case "GetKeyInfo": registry.GetKeyInfo(Hklm, R64, key); break;
            case "GetValue": registry.GetValue(Hklm, R64, key, "v"); break;
            case "GetSubKeyNames": registry.GetSubKeyNames(Hklm, R64, key); break;
            case "CreateKey": registry.CreateKey(Hklm, R64, key); break;
            case "SetValue": registry.SetValue(Hklm, R64, key, "v", RegistryValue.String("evil")); break;
            case "DeleteValue": registry.DeleteValue(Hklm, R64, key, "v"); break;
            case "DeleteKeyTree": registry.DeleteKeyTree(Hklm, R64, key); break;
            default: throw new ArgumentOutOfRangeException(nameof(operation));
        }
    }
}
