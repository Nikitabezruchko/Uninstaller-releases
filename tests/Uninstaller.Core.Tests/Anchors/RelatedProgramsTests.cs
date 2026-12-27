using Microsoft.Extensions.Logging.Abstractions;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Msi;
using Uninstaller.Core.Tests.Safety;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Anchors;

/// <summary>F-027 FR-2, FR-9 (ADR-003 p.6 ed. 3): related records are part of the target; the target set is deduplicated.</summary>
public sealed class RelatedProgramsTests
{
    private const string FooCode = "{AAAAAAAA-0000-0000-0000-000000000001}";
    private const string HiddenCode = "{AAAAAAAA-0000-0000-0000-000000000002}";
    private const string LegacyCode = "{AAAAAAAA-0000-0000-0000-000000000003}";
    private const string Upgrade = "{BBBBBBBB-1111-2222-3333-444455556666}";

    [Fact]
    public async Task AC17_ChildAndSameProductCodeRecords_AreAnchorsOfTheTargetNotForeign()
    {
        using var world = new AnchorWorld();
        world.Add("reg:HKLM:64:Foo", "Foo", @"C:\Program Files\Foo", configure: d => d with { KeyName = "Foo", ProductCode = FooCode },
            keys: [@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Foo"]);
        world.Add("reg:HKLM:64:FooUpdate", "Foo Update", @"C:\Program Files\Foo\Update", uninstall: "\"C:\\Program Files\\Foo\\Update\\upd.exe\"",
            configure: d => d with { KeyName = "FooUpdate", ParentKeyName = "foo" },
            keys: [@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\FooUpdate"]);
        world.Add("reg:HKLM:32:Foo", "Foo (x86)", @"C:\Program Files (x86)\Foo", configure: d => d with { ProductCode = FooCode.ToLowerInvariant() },
            keys: [@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Foo"]);

        var targets = await world.CaptureAsync("reg:HKLM:64:Foo");
        var index = await world.IndexAsync(targets);

        var anchors = targets.Primary.Anchors;
        Assert.Equivalent(new[] { "reg:HKLM:64:FooUpdate", "reg:HKLM:32:Foo" }, anchors.RelatedPrograms.Select(p => p.Value));
        Assert.Equivalent(new[] { @"C:\Program Files\Foo", @"C:\Program Files\Foo\Update", @"C:\Program Files (x86)\Foo" }, AnchorWorld.Roots(targets.Primary));
        Assert.Contains(world.Path(@"C:\Program Files\Foo\Update\upd.exe"), anchors.Executables);
        Assert.Equal(3, anchors.UninstallKeys.Length);
        Assert.Empty(index.Foreign);
        VerdictAssert.Allowed(world.Guard.Evaluate(world.File(@"C:\Program Files\Foo\Update\x.dll"), new() { Index = index }));
    }

    [Fact]
    public async Task ParentKeyNameInAnotherHive_NotRelated()
    {
        using var world = new AnchorWorld();
        world.Add("reg:HKLM:64:Foo", "Foo", configure: d => d with { KeyName = "Foo" });
        world.Add("reg:HKCU:64:Plugin", "Plugin", configure: d => d with { KeyName = "Plugin", ParentKeyName = "Foo", Scope = InstallScope.CurrentUser });

        var targets = await world.CaptureAsync("reg:HKLM:64:Foo");
        var index = await world.IndexAsync(targets);

        Assert.Empty(targets.Primary.Anchors.RelatedPrograms);
        Assert.Equal(["reg:HKCU:64:Plugin"], AnchorWorld.Ids(index.Foreign));
    }

    [Fact]
    public async Task AC18_SameUpgradeCode_OnlyTheHiddenRecordIsRelated()
    {
        using var world = new AnchorWorld();
        var upgradeKey = $@"{MsiUpgradeCodes.MachineRoot}\{Pack(Upgrade)}";
        foreach (var code in new[] { FooCode, HiddenCode, LegacyCode })
        {
            world.System.Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, upgradeKey, Pack(code), RegistryValue.String(string.Empty));
        }

        world.Add("foo", "Foo", configure: d => d with { ProductCode = FooCode });
        world.Add("hidden", "Foo Core", @"C:\Program Files\Foo Core", configure: d => d with { ProductCode = HiddenCode, SystemComponent = true });
        world.Add("legacy", "Foo Legacy", @"C:\Program Files\Foo Legacy", configure: d => d with { ProductCode = LegacyCode });

        var targets = await world.CaptureAsync("foo");
        var index = await world.IndexAsync(targets);

        Assert.Equal(["hidden"], targets.Primary.Anchors.RelatedPrograms.Select(p => p.Value));
        Assert.Equal([Upgrade], targets.Primary.Anchors.UpgradeCodes);
        Assert.Equal(["legacy"], AnchorWorld.Ids(index.Foreign));
    }

    [Fact]
    public async Task AC22_DuplicatesAndRelatedAdditional_IncludedOnceSetIsReadOnly()
    {
        using var world = new AnchorWorld();
        world.Add("A", "Alpha Launcher", configure: d => d with { KeyName = "A" });
        world.Add("B", "Bravo Game");
        world.Add("C", "Alpha Helper", configure: d => d with { KeyName = "C", ParentKeyName = "A" });

        var targets = await world.CaptureAsync("A", "B", "B", "A", "C");

        Assert.Equal("A", targets.Primary.Program.Value);
        Assert.Equal(["B"], targets.Additional.Select(t => t.Program.Value));
        Assert.Equal(["C"], targets.Primary.Anchors.RelatedPrograms.Select(p => p.Value));
        Assert.Throws<NotSupportedException>(() => ((IList<RemovalTarget>)targets.Additional).Add(targets.Primary));
        Assert.Throws<NotSupportedException>(() => ((IList<RemovalTarget>)targets.All).RemoveAt(0));
    }

    [Fact]
    public async Task MissingPrimary_Throws_MissingAdditional_Skipped()
    {
        using var world = new AnchorWorld();
        world.Add("A", "Alpha");

        await Assert.ThrowsAsync<InvalidOperationException>(() => world.CaptureAsync("nope"));
        var targets = await world.CaptureAsync("A", "gone");

        Assert.Empty(targets.Additional);
    }

    [Fact]
    public void MsiUpgradeCodes_UnpacksPackedGuidsAndReadsBothHives()
    {
        Assert.Equal("{90120000-0030-0000-0000-0000000FF1CE}", MsiUpgradeCodes.Unpack("00002109030000000000000000F01FEC"));
        Assert.Null(MsiUpgradeCodes.Unpack("not-a-guid"));

        var registry = new FakeRegistry();
        registry.AddValue(RegistryHive.CurrentUser, RegistryView.Registry64, $@"{MsiUpgradeCodes.UserRoot}\{Pack(Upgrade)}", Pack(FooCode), RegistryValue.String(string.Empty));
        var codes = MsiUpgradeCodes.Read(registry, NullLogger.Instance);

        Assert.Equal([Upgrade], codes.Find(FooCode.ToLowerInvariant()));
        Assert.Empty(codes.Find(LegacyCode));
        Assert.True(registry.Log.IsEmpty);
    }

    [Fact]
    public void MsiUpgradeCodes_ReadError_EmptyMapAndWarning()
    {
        var registry = new FakeRegistry();
        registry.AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, MsiUpgradeCodes.MachineRoot);
        registry.InjectFault(FakeRegistryOperation.GetSubKeyNames, RegistryHive.LocalMachine, RegistryView.Registry64, MsiUpgradeCodes.MachineRoot, IoErrorKind.AccessDenied);
        var log = new Testing.ListLogger();

        var codes = MsiUpgradeCodes.Read(registry, log);

        Assert.Same(MsiUpgradeCodes.Empty, codes);
        Assert.Single(log.Warnings);
    }

    /// <summary>"{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}" → the Windows Installer packed form.</summary>
    private static string Pack(string guid)
    {
        var hex = guid.Trim('{', '}').Replace("-", string.Empty, StringComparison.Ordinal);
        var tail = string.Concat(Enumerable.Range(0, 8).Select(i => $"{hex[16 + (2 * i) + 1]}{hex[16 + (2 * i)]}"));
        return new string([.. hex[..8].Reverse()]) + new string([.. hex[8..12].Reverse()]) + new string([.. hex[12..16].Reverse()]) + tail;
    }
}
