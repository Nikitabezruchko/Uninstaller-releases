using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Safety.Rules;
using Uninstaller.Core.Tests.Anchors;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Safety;

/// <summary>S-09 (F-029 FR-7, AC-14..AC-17): SharedDLLs counters and Windows Installer components with foreign clients.</summary>
public sealed class SharedFileRuleTests
{
    private const string Root = @"C:\Program Files\Zorbix";
    private const string SharedDlls = @"SOFTWARE\Microsoft\Windows\CurrentVersion\SharedDLLs";
    private const string UserData = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData";
    private const string ForeignCode = "{12345678-ABCD-EF01-2345-6789ABCDEF01}";
    private const string ForeignPacked = "87654321DCBA10FE32547698BADCFE10";
    private const string OwnCode = "{11111111-2222-3333-4444-555555555555}";
    private const string OwnPacked = "11111111222233334444555555555555";

    private readonly ListLogger<SharedFileRule> _ruleLog = new();

    private SafetyGuard Guard(AnchorWorld world) => new(
        world.Normalizer,
        world.System.Environment,
        world.System.FileSystem,
        world.System.Registry,
        world.Settings,
        [new ForeignRootRule(), new SharedFileRule(world.System.Registry, world.Normalizer, _ruleLog)],
        world.GuardLog);

    private static AnchorWorld World()
    {
        var world = new AnchorWorld();
        world.Files.AddFile(@"C:\Windows\System32\msiexec.exe").AddFile($@"{Root}\common.dll").AddFile($@"{Root}\z.exe");
        world.Add("z", "Zorbix", Root, uninstall: "MsiExec.exe /X" + OwnCode);
        world.Add("other", "Quillon Suite", @"C:\Program Files\Quillon", uninstall: "MsiExec.exe /X" + ForeignCode);
        return world;
    }

    private static async Task<SafetyContext> Context(AnchorWorld world) =>
        new() { Index = await world.IndexAsync(await world.CaptureAsync("z")) };

    [Fact]
    public async Task S09_AC15_CounterGrewAfterTheScan_RecheckRejects()
    {
        using var world = World();
        world.System.Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry32, SharedDlls, $@"{Root}\common.dll", RegistryValue.DWord(1));
        var guard = Guard(world);
        var context = await Context(world);
        var file = world.File($@"{Root}\common.dll");

        VerdictAssert.Allowed(guard.Evaluate(file, context));
        world.System.Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry32, SharedDlls, $@"{Root}\common.dll", RegistryValue.DWord(2));

        VerdictAssert.Allowed(guard.Evaluate(file, context)); // the scan decision uses the snapshot of the run
        VerdictAssert.Rejected(guard.Recheck(file, context), SafetyRuleId.S09, SafetyReason.SharedDll);
    }

    /// <summary>P-87: what uses a shared file stays with it even where the file itself is refused for another reason first.</summary>
    [Theory]
    [InlineData(@"E:\Apps\svc.exe")] // S-12: the volume is not supported
    [InlineData(@"C:\Windows\System32\bar.dll")] // S-03
    [InlineData(@"C:\Program Files\Quillon\q.dll")] // S-05
    public async Task FindSharedUse_AnotherRuleRefusesTheFileFirst_StillShared(string path)
    {
        using var world = World();
        world.System.Environment.AddVolume(@"E:\", VolumeKind.Fixed, "exFAT");
        world.Files.AddFile(path);
        var guard = Guard(world);
        var context = await Context(world);
        var file = world.File(path);

        Assert.Null(guard.FindSharedUse(file.Path, context, isRecheck: true));
        world.System.Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, SharedDlls, path, RegistryValue.DWord(2));

        Assert.NotEqual(SafetyRuleId.S09, guard.Recheck(file, context).Rule);
        VerdictAssert.Rejected(guard.FindSharedUse(file.Path, context, isRecheck: true)!, SafetyRuleId.S09, SafetyReason.SharedDll);
        VerdictAssert.Rejected(guard.FindSharedUse(file.Path, await Context(world), isRecheck: false)!, SafetyRuleId.S09, SafetyReason.SharedDll);
    }

    [Fact]
    public async Task FindSharedUse_CountersCannotBeRead_IsARefusal()
    {
        using var world = World();
        var guard = Guard(world);
        var context = await Context(world);
        var file = world.File($@"{Root}\common.dll");
        world.System.Registry.InjectFault(FakeRegistryOperation.GetValue, RegistryHive.LocalMachine, RegistryView.Registry64, SharedDlls, IoErrorKind.AccessDenied);

        VerdictAssert.Rejected(guard.FindSharedUse(file.Path, context, isRecheck: true)!, SafetyRuleId.S09, SafetyReason.CheckFailed);
    }

    [Fact]
    public async Task S09_AC17_CounterIsAString_Rejected()
    {
        using var world = World();
        world.System.Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, SharedDlls, $@"{Root}\common.dll", RegistryValue.String("abc"));

        var verdict = Guard(world).Evaluate(world.File($@"{Root}\common.dll"), await Context(world));

        VerdictAssert.Rejected(verdict, SafetyRuleId.S09, SafetyReason.SharedDll);
    }

    [Fact]
    public async Task S09_AC16_MsiComponentWithAForeignClient_RejectedOwnClientAllowed()
    {
        using var world = World();
        world.System.Registry
            .AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{UserData}\S-1-5-18\Components\0A1B2C3D4E5F60718293A4B5C6D7E8F9", ForeignPacked, RegistryValue.String($@"{Root}\common.dll"))
            .AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{UserData}\S-1-5-18\Components\0A1B2C3D4E5F60718293A4B5C6D7E8F9", OwnPacked, RegistryValue.String($@"{Root}\common.dll"))
            .AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, $@"{UserData}\S-1-5-18\Components\FFFF2C3D4E5F60718293A4B5C6D7E8F9", OwnPacked, RegistryValue.String($@"{Root}\z.exe"));
        var guard = Guard(world);
        var context = await Context(world);

        var shared = guard.Evaluate(world.File($@"{Root}\common.dll"), context);

        VerdictAssert.Rejected(shared, SafetyRuleId.S09, SafetyReason.SharedMsiComponent);
        Assert.Equal(["other"], shared.Programs.Select(p => p.Value));
        Assert.Equal(ForeignCode, shared.Subject);
        VerdictAssert.Allowed(guard.Evaluate(world.File($@"{Root}\z.exe"), context));
        VerdictAssert.Rejected(guard.Recheck(world.File($@"{Root}\common.dll"), context), SafetyRuleId.S09, SafetyReason.SharedMsiComponent);
    }

    [Fact]
    public async Task S09_AC16_InstallerDataUnavailable_OnlySharedDllsCheckedAndLogged()
    {
        using var world = World();
        world.System.Registry
            .AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, SharedDlls, $@"{Root}\common.dll", RegistryValue.DWord(2))
            .AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, UserData)
            .DenyAccess(RegistryHive.LocalMachine, RegistryView.Registry64, UserData);
        var guard = Guard(world);
        var context = await Context(world);

        VerdictAssert.Rejected(guard.Evaluate(world.File($@"{Root}\common.dll"), context), SafetyRuleId.S09, SafetyReason.SharedDll);
        VerdictAssert.Allowed(guard.Evaluate(world.File($@"{Root}\z.exe"), context));
        Assert.Contains(_ruleLog.Entries, e => e.Message.Contains("Windows Installer data is unavailable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FoldersAndKeys_NotItsBusiness()
    {
        using var world = World();
        world.System.Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, SharedDlls, Root, RegistryValue.DWord(5));

        VerdictAssert.Allowed(Guard(world).Evaluate(world.Folder(Root), await Context(world)));
    }
}
