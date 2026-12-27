using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Settings;
using Uninstaller.Platform.IntegrationTests.Sandbox;

namespace Uninstaller.Platform.IntegrationTests.Quarantine;

[Collection(RegistryLoadCollection.Name)]
public sealed class RegistryQuarantineTests : SandboxTestBase
{
    private const RegistryHive Cu = RegistryHive.CurrentUser;
    private const RegistryView View = RegistryView.Registry64;
    private string App => Sandbox.RegistryRoot + @"\App";

    private QuarantineSession Session()
    {
        var root = Path.Combine(Sandbox.Directory, "Q");
        IFileSystem files = Sandbox.FileSystem;
        if (!SandboxEnvironment.IsElevated)
        {
            Directory.CreateDirectory(root);
            files = new SandboxedFileSystem(files, Sandbox) { SimulatedAdminRoot = root };
        }

        var store = new QuarantineStore(files, Sandbox.Registry, Sandbox.Environment, Substitute.For<ISettingsStore>(),
            Substitute.For<ISafetyGuard>(), Substitute.For<IJournal>(), TimeProvider.System, [],
            NullLogger<QuarantineStore>.Instance, _ => root);
        return store.OpenSession(new(new("App", null, null, "reg:App"), false, QuarantineMode.Quarantine));
    }

    private RegistryPath Key() => new PathNormalizer(Sandbox.Environment, Sandbox.FileSystem)
        .NormalizeRegistryKey(Cu, View, App, PathInputKind.Literal).Value!;

    [Fact]
    public async Task KeyTree_ExactCopyInSandbox()
    {
        var registry = Sandbox.Registry;
        var settings = App + @"\Settings";
        registry.CreateKey(Cu, View, settings);
        RegistryValue[] values = [RegistryValue.String("default"), RegistryValue.ExpandString(@"%APPDATA%\x"),
            RegistryValue.MultiString("a", "", "b"), RegistryValue.Binary(0, 255), RegistryValue.DWord(42),
            RegistryValue.QWord(123), RegistryValue.None(0), RegistryValue.Raw(0x55, 9), RegistryValue.String("")];
        var expected = new Dictionary<string, RegistryValueBytes>();
        foreach (var value in values)
        {
            var name = expected.Count == 0 ? "" : $"v{expected.Count}";
            registry.SetValue(Cu, View, settings, name, value);
            expected.Add(name, registry.GetValueBytes(Cu, View, settings, name)!);
        }

        var result = await Session().QuarantineKeyAsync(Key(), TestContext.Current.CancellationToken);
        Assert.Equal(RegistryQuarantineStatus.Quarantined, result.Status);
        Assert.False(registry.KeyExists(Cu, View, App));
        var copy = RegFileReader.TryRead(Sandbox.FileSystem.ReadAllBytes(result.Item!.SlotPath!), out _)!;
        Assert.Equal(App, copy.RootPhysicalSubKey);
        Assert.Equal(["", "Settings"], copy.Keys.Select(k => k.RelativePath));
        Assert.Equal(expected, copy.Keys[1].Values.ToDictionary(v => v.Name, v => v.Value));
    }

    [Fact]
    [Trait("Category", "Performance")]
    public async Task ThousandChildren_TenThousandValues_WithinThreeSeconds()
    {
        using (var app = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(App))
        {
            for (var i = 0; i < 1000; i++)
            {
                using var child = app.CreateSubKey($"Child{i}");
                for (var j = 0; j < 10; j++)
                {
                    child.SetValue($"Value{j}", j);
                }
            }
        }

        var session = Session();
        var key = Key();
        var timer = Stopwatch.StartNew();
        var result = await session.QuarantineKeyAsync(key, TestContext.Current.CancellationToken);
        timer.Stop();
        Assert.Equal(RegistryQuarantineStatus.Quarantined, result.Status);
        Assert.True(timer.Elapsed <= TimeSpan.FromSeconds(3), timer.Elapsed.ToString());
    }

    [SandboxFact]
    public void DeniedWrite_HasAccessReturnsFalse()
    {
        Sandbox.Registry.CreateKey(Cu, View, App);
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(App, Microsoft.Win32.RegistryKeyPermissionCheck.ReadWriteSubTree,
            RegistryRights.ReadPermissions | RegistryRights.ChangePermissions)!;
        var acl = key.GetAccessControl();
        var deny = new RegistryAccessRule(new SecurityIdentifier(Sandbox.Environment.CurrentUserSid),
            RegistryRights.SetValue, AccessControlType.Deny);
        acl.AddAccessRule(deny);
        key.SetAccessControl(acl);
        try
        {
            Assert.False(Sandbox.Registry.HasAccess(Cu, View, App, RegistryAccess.WriteValues));
        }
        finally
        {
            acl.RemoveAccessRuleSpecific(deny);
            key.SetAccessControl(acl);
        }
    }
}
