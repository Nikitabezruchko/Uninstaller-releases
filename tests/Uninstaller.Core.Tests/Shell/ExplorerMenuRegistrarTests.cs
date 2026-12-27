using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Shell;
using Uninstaller.Core.Tests.Anchors;
using Uninstaller.Core.Tests.Safety;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;
using Uninstaller.Testing.Paths;

namespace Uninstaller.Core.Tests.Shell;

/// <summary>F-078 AC-1, AC-2 on the fake registry (S-17).</summary>
public sealed class ExplorerMenuRegistrarTests
{
    private const RegistryHive Cu = RegistryHive.CurrentUser;
    private const RegistryView R64 = RegistryView.Registry64;
    private const string Shell = @"Software\Classes\SystemFileAssociations\.exe\shell";
    private const string Own = Shell + @"\Uninstaller.6F1D2C3A.Uninstall";
    private const string OwnLnk = @"Software\Classes\SystemFileAssociations\.lnk\shell\Uninstaller.6F1D2C3A.Uninstall";

    private readonly FakeRegistry _registry = new();

    private ExplorerMenuRegistrar Registrar => new(_registry, new ListLogger<ExplorerMenuRegistrar>());

    private string? Text(string key, string name) => (_registry.GetValue(Cu, R64, key, name) as RegistryStringValue)?.Value;

    [Fact]
    public void Apply_CreatesExactlyTheTwoKeys_AndRemoveKeepsTheNeighbours()
    {
        _registry.AddValue(Cu, R64, Shell + @"\Other", "MUIVerb", RegistryValue.String("x"));

        Registrar.Apply(new ExplorerMenuSpec(@"C:\App\u.exe", "Uninstall"));

        Assert.Equal(8, _registry.CallCount(FakeRegistryOperation.SetValue)); // and nothing else is written
        Assert.Equal(["Other", "Uninstaller.6F1D2C3A.Uninstall"], _registry.GetSubKeyNames(Cu, R64, Shell).Order());
        foreach (var key in new[] { Own, OwnLnk })
        {
            Assert.Equal("Uninstall", Text(key, "MUIVerb"));
            Assert.Equal("\"C:\\App\\u.exe\",0", Text(key, "Icon"));
            Assert.Equal("Single", Text(key, "MultiSelectModel"));
            Assert.Equal("\"C:\\App\\u.exe\" --uninstall \"%1\"", Text(key + @"\command", ""));
        }

        Registrar.Remove();

        Assert.Equal(["Other"], _registry.GetSubKeyNames(Cu, R64, Shell));
        Assert.True(_registry.KeyExists(Cu, R64, @"Software\Classes\SystemFileAssociations\.lnk\shell"));
    }

    [Fact]
    public void Apply_Again_WritesNothing_AndRepairsOnlyWhatDiffers()
    {
        Registrar.Apply(new ExplorerMenuSpec(@"C:\Old\u.exe", "Uninstall"));
        var writes = _registry.CallCount(FakeRegistryOperation.SetValue);

        Registrar.Apply(new ExplorerMenuSpec(@"C:\Old\u.exe", "Uninstall"));
        Assert.Equal(writes, _registry.CallCount(FakeRegistryOperation.SetValue));

        _registry.DeleteKeyTree(Cu, R64, OwnLnk); // removed from outside
        Registrar.Apply(new ExplorerMenuSpec(@"D:\New\u.exe", "Uninstall")); // and the application was moved

        Assert.Equal("\"D:\\New\\u.exe\" --uninstall \"%1\"", Text(Own + @"\command", ""));
        Assert.Equal("\"D:\\New\\u.exe\" --uninstall \"%1\"", Text(OwnLnk + @"\command", ""));
    }

    [Fact]
    public void ForeignLinkOnTheWay_NothingIsWrittenOrDeleted()
    {
        _registry.AddKey(Cu, R64, @"Software\Elsewhere\Uninstaller.6F1D2C3A.Uninstall");
        _registry.AddLink(Cu, R64, Shell, @"HKCU\Software\Elsewhere");

        Assert.Throws<SystemIoException>(() => Registrar.Apply(new ExplorerMenuSpec(@"C:\App\u.exe", "Uninstall")));
        Assert.Throws<SystemIoException>(() => Registrar.Remove());

        Assert.Equal(0, _registry.CallCount(FakeRegistryOperation.SetValue));
        Assert.Equal(0, _registry.CallCount(FakeRegistryOperation.DeleteKeyTree));
    }

    [Fact]
    public void Remove_TheOwnKeyIsALink_NeitherTheLinkNorTheTargetIsDeleted()
    {
        _registry.AddKey(Cu, R64, @"Software\Elsewhere");
        _registry.AddLink(Cu, R64, Own, @"HKCU\Software\Elsewhere");

        Registrar.Remove();

        Assert.True(_registry.KeyExists(Cu, R64, Own));
        Assert.True(_registry.KeyExists(Cu, R64, @"Software\Elsewhere"));
        Assert.Equal(0, _registry.CallCount(FakeRegistryOperation.DeleteKeyTree));
    }

    [Theory]
    [InlineData(@"Software\Classes\WOW6432Node\SystemFileAssociations\.exe\shell\Uninstaller.6F1D2C3A.Uninstall")]
    [InlineData(Own)]
    [InlineData(Own + @"\command")]
    [InlineData(OwnLnk)]
    public void S04_OwnKeysAndValues_AreNeverTargetsOfARemoval(string subKey)
    {
        using var world = new AnchorWorld();
        var path = TestPaths.Key(@"HKCU\" + subKey);

        foreach (FindingTarget target in new FindingTarget[] { new RegistryKeyTarget(path), new RegistryValueTarget(path, "MUIVerb"), new RegistryValueTarget(path, "") })
        {
            VerdictAssert.Rejected(world.Guard.Evaluate(target, new SafetyContext()), SafetyRuleId.S04, SafetyReason.ProtectedKey);
            VerdictAssert.Rejected(world.Guard.Recheck(target, new SafetyContext()), SafetyRuleId.S04, SafetyReason.ProtectedKey);
        }
    }

    [Fact]
    public void S04_ANeighbourVerbStaysRemovable()
    {
        using var world = new AnchorWorld();

        VerdictAssert.Allowed(world.Guard.Evaluate(new RegistryKeyTarget(TestPaths.Key(@"HKCU\" + Shell + @"\Other")), new SafetyContext()));
    }
}
