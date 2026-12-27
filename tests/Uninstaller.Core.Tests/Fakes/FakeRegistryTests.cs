using Uninstaller.Core.Abstractions;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Fakes;

public sealed class FakeRegistryTests
{
    private const RegistryHive Hklm = RegistryHive.LocalMachine;
    private const RegistryHive Hkcu = RegistryHive.CurrentUser;
    private const RegistryView R64 = RegistryView.Registry64;
    private const RegistryView R32 = RegistryView.Registry32;

    public static TheoryData<RegistryValue> AllTypes =>
    [
        RegistryValue.None(),
        RegistryValue.None(0xDE, 0xAD),
        RegistryValue.String("Discord"),
        RegistryValue.String(string.Empty),
        RegistryValue.ExpandString(@"%ProgramFiles%\App\app.exe"),
        RegistryValue.Binary(0, 1, 2, 255),
        RegistryValue.DWord(0xFFFFFFFF),
        RegistryValue.QWord(0xFFFFFFFFFFFFFFFF),
        RegistryValue.MultiString("a", string.Empty, "b", string.Empty),
        RegistryValue.MultiString(),
        RegistryValue.Raw(0x20, 1, 2, 3),
        RegistryValue.Raw(5, 0, 0, 0, 1),
    ];

    [Fact]
    public void GetValue_ExpandString_ReturnsUnexpanded()
    {
        IRegistry registry = new FakeRegistry()
            .AddValue(Hklm, R64, @"SOFTWARE\App", "Path", RegistryValue.ExpandString(@"%ProgramFiles%\App\app.exe"));

        var value = registry.GetValue(Hklm, R64, @"SOFTWARE\App", "Path");

        var expand = Assert.IsType<RegistryExpandStringValue>(value);
        Assert.Equal(RegistryValueType.ExpandString, expand.Type);
        Assert.Equal(@"%ProgramFiles%\App\app.exe", expand.Value);
    }

    [Theory]
    [MemberData(nameof(AllTypes))]
    public void SetThenGet_AllTypes_RoundTripExactly(RegistryValue written)
    {
        IRegistry registry = new FakeRegistry().AddKey(Hkcu, R64, @"Software\App");

        registry.SetValue(Hkcu, R64, @"Software\App", "v", written);
        var read = registry.GetValue(Hkcu, R64, @"Software\App", "v");

        Assert.Equal(written, read);
        Assert.Equal(written.Type, read!.Type);
    }

    [Fact]
    public void UnknownType_IsReturnedWithCodeAndRawBytes()
    {
        IRegistry registry = new FakeRegistry().AddValue(Hkcu, R64, "Software", "x", RegistryValue.Raw(0x20, 9, 8, 7));

        var raw = Assert.IsType<RegistryRawValue>(registry.GetValue(Hkcu, R64, "Software", "x"));

        Assert.Equal(0x20u, (uint)raw.Type);
        Assert.Equal([9, 8, 7], raw.Data);
    }

    [Fact]
    public void Wow6432Node_VisibleOnlyIn32BitView()
    {
        IRegistry registry = new FakeRegistry().AddKey(Hklm, R64, @"SOFTWARE\WOW6432Node\Vendor");

        Assert.True(registry.KeyExists(Hklm, R32, @"SOFTWARE\Vendor"));
        Assert.False(registry.KeyExists(Hklm, R64, @"SOFTWARE\Vendor"));
        Assert.Contains("Vendor", registry.GetSubKeyNames(Hklm, R32, "SOFTWARE"));
        Assert.DoesNotContain("Vendor", registry.GetSubKeyNames(Hklm, R64, "SOFTWARE"));
        Assert.Contains("WOW6432Node", registry.GetSubKeyNames(Hklm, R64, "SOFTWARE"));
    }

    [Fact]
    public void Registry32_PathAlreadyUnderWow6432Node_IsNotDoubled()
    {
        IRegistry registry = new FakeRegistry().AddKey(Hklm, R64, @"SOFTWARE\WOW6432Node\Vendor");

        Assert.True(registry.KeyExists(Hklm, R32, @"SOFTWARE\WOW6432Node\Vendor"));
    }

    [Fact]
    public void DeleteKeyTree_In32BitView_DeletesWow6432NodeKeyOnly()
    {
        var registry = new FakeRegistry()
            .AddKey(Hklm, R64, @"SOFTWARE\WOW6432Node\Vendor\Sub")
            .AddKey(Hklm, R64, @"SOFTWARE\Vendor");

        registry.DeleteKeyTree(Hklm, R32, @"SOFTWARE\Vendor");

        Assert.False(registry.KeyExists(Hklm, R64, @"SOFTWARE\WOW6432Node\Vendor"));
        Assert.True(registry.KeyExists(Hklm, R64, @"SOFTWARE\Vendor"));
        var deletion = Assert.Single(registry.Log.HardDeletions);
        Assert.Equal(MutationKind.DeleteRegistryKeyTree, deletion.Kind);
        Assert.Equal(@"HKLM\SOFTWARE\Vendor", deletion.Target);
        Assert.Equal(R32, deletion.View);
        Assert.Null(deletion.Failure);
    }

    [Fact]
    public void Hkcu_IsSharedBetweenViews()
    {
        IRegistry registry = new FakeRegistry().AddKey(Hkcu, R64, @"Software\Vendor");

        Assert.True(registry.KeyExists(Hkcu, R32, @"Software\Vendor"));
    }

    [Fact]
    public void HklmOutsideSoftware_IsSharedBetweenViews()
    {
        IRegistry registry = new FakeRegistry().AddKey(Hklm, R64, @"SYSTEM\CurrentControlSet\Services\X");

        Assert.True(registry.KeyExists(Hklm, R32, @"SYSTEM\CurrentControlSet\Services\X"));
    }

    [Theory]
    [InlineData((RegistryView)0)]
    [InlineData((RegistryView)5)]
    public void UndefinedView_Throws(RegistryView view)
    {
        IRegistry registry = new FakeRegistry();

        Assert.Throws<ArgumentOutOfRangeException>(() => registry.KeyExists(Hklm, view, "SOFTWARE"));
        Assert.Throws<ArgumentOutOfRangeException>(() => registry.CreateKey(Hklm, view, "SOFTWARE"));
    }

    [Fact]
    public void UndefinedHive_Throws()
    {
        IRegistry registry = new FakeRegistry();

        Assert.Throws<ArgumentOutOfRangeException>(() => registry.KeyExists(default, R64, "SOFTWARE"));
    }

    [Theory]
    [InlineData(@"\SOFTWARE")]
    [InlineData(@"SOFTWARE\")]
    [InlineData(@"SOFTWARE\\X")]
    public void MalformedSubKey_Throws(string subKey)
    {
        IRegistry registry = new FakeRegistry();

        Assert.Throws<ArgumentException>(() => registry.KeyExists(Hklm, R64, subKey));
    }

    [Fact]
    public void Mutations_OnHiveRoot_Throw()
    {
        var registry = new FakeRegistry();

        Assert.Throws<ArgumentException>(() => registry.CreateKey(Hklm, R64, string.Empty));
        Assert.Throws<ArgumentException>(() => registry.DeleteKeyTree(Hklm, R64, string.Empty));
        Assert.Throws<ArgumentException>(() => registry.SetValue(Hklm, R64, string.Empty, "x", RegistryValue.DWord(1)));
        Assert.Throws<ArgumentException>(() => registry.DeleteValue(Hklm, R64, string.Empty, "x"));
        Assert.True(registry.Log.IsEmpty);
    }

    [Fact]
    public void HiveRoot_AlwaysExists()
    {
        IRegistry registry = new FakeRegistry();

        Assert.True(registry.KeyExists(Hklm, R64, string.Empty));
        Assert.True(registry.KeyExists(Hkcu, R32, string.Empty));
    }

    [Fact]
    public void Names_AreCaseInsensitive_AndEnumeratedInStoredCase()
    {
        IRegistry registry = new FakeRegistry().AddValue(Hkcu, R64, @"Software\Discord", "InstallPath", RegistryValue.String("x"));

        Assert.True(registry.KeyExists(Hkcu, R64, @"software\discord"));
        Assert.Equal(RegistryValue.String("x"), registry.GetValue(Hkcu, R64, @"SOFTWARE\DISCORD", "installpath"));
        Assert.Equal(["Discord"], registry.GetSubKeyNames(Hkcu, R64, "software"));
        Assert.Equal(["InstallPath"], registry.GetValueNames(Hkcu, R64, @"software\discord"));
    }

    [Fact]
    public void DefaultValue_IsListedAndReadable()
    {
        IRegistry registry = new FakeRegistry()
            .AddValue(Hkcu, R64, @"Software\App", string.Empty, RegistryValue.String("default"))
            .AddValue(Hkcu, R64, @"Software\App", "Other", RegistryValue.DWord(1));

        Assert.Equal([string.Empty, "Other"], registry.GetValueNames(Hkcu, R64, @"Software\App"));
        Assert.Equal(RegistryValue.String("default"), registry.GetValue(Hkcu, R64, @"Software\App", string.Empty));
    }

    [Fact]
    public void MissingKeyOrValue_PointReadsReturnFalseOrNull()
    {
        IRegistry registry = new FakeRegistry().AddKey(Hkcu, R64, @"Software\App");

        Assert.False(registry.KeyExists(Hkcu, R64, @"Software\Nope"));
        Assert.Null(registry.GetValue(Hkcu, R64, @"Software\Nope", "x"));
        Assert.Null(registry.GetValue(Hkcu, R64, @"Software\App", "x"));
    }

    [Fact]
    public void MissingKey_EnumerationsAndMutationsThrowNotFound()
    {
        IRegistry registry = new FakeRegistry().AddKey(Hkcu, R64, @"Software\App");

        AssertKind(IoErrorKind.NotFound, () => registry.GetSubKeyNames(Hkcu, R64, @"Software\Nope"));
        AssertKind(IoErrorKind.NotFound, () => registry.GetValueNames(Hkcu, R64, @"Software\Nope"));
        AssertKind(IoErrorKind.NotFound, () => registry.SetValue(Hkcu, R64, @"Software\Nope", "x", RegistryValue.DWord(1)));
        AssertKind(IoErrorKind.NotFound, () => registry.DeleteValue(Hkcu, R64, @"Software\Nope", "x"));
        AssertKind(IoErrorKind.NotFound, () => registry.DeleteValue(Hkcu, R64, @"Software\App", "x"));
        AssertKind(IoErrorKind.NotFound, () => registry.DeleteKeyTree(Hkcu, R64, @"Software\Nope"));
    }

    [Fact]
    public void DeniedKey_ExistsButReadsAndChangesThrowAccessDenied()
    {
        IRegistry registry = new FakeRegistry()
            .AddValue(Hkcu, R64, @"Software\Locked\Sub", "x", RegistryValue.DWord(1))
            .DenyAccess(Hkcu, R64, @"Software\Locked");

        Assert.True(registry.KeyExists(Hkcu, R64, @"Software\Locked"));
        AssertKind(IoErrorKind.AccessDenied, () => registry.GetSubKeyNames(Hkcu, R64, @"Software\Locked"));
        AssertKind(IoErrorKind.AccessDenied, () => registry.GetValueNames(Hkcu, R64, @"Software\Locked\Sub"));
        AssertKind(IoErrorKind.AccessDenied, () => registry.GetValue(Hkcu, R64, @"Software\Locked\Sub", "x"));
        AssertKind(IoErrorKind.AccessDenied, () => registry.SetValue(Hkcu, R64, @"Software\Locked", "y", RegistryValue.DWord(2)));
        AssertKind(IoErrorKind.AccessDenied, () => registry.CreateKey(Hkcu, R64, @"Software\Locked\New"));
    }

    [Fact]
    public void DeleteKeyTree_WithDeniedKeyInSubtree_DeletesNothing()
    {
        var registry = new FakeRegistry()
            .AddKey(Hkcu, R64, @"Software\App\Open")
            .AddKey(Hkcu, R64, @"Software\App\Locked")
            .DenyAccess(Hkcu, R64, @"Software\App\Locked");

        AssertKind(IoErrorKind.AccessDenied, () => registry.DeleteKeyTree(Hkcu, R64, @"Software\App"));

        Assert.True(registry.KeyExists(Hkcu, R64, @"Software\App\Open"));
        var attempt = Assert.Single(registry.Log.HardDeletions);
        Assert.Equal(IoErrorKind.AccessDenied, attempt.Failure);
    }

    [Fact]
    public void CreateKey_CreatesIntermediates_AndIsIdempotent()
    {
        var registry = new FakeRegistry();

        registry.CreateKey(Hkcu, R64, @"Software\A\B\C");
        registry.CreateKey(Hkcu, R64, @"Software\A\B\C");

        Assert.True(registry.KeyExists(Hkcu, R64, @"Software\A\B"));
        Assert.True(registry.KeyExists(Hkcu, R64, @"Software\A\B\C"));
        Assert.Equal(2, registry.Log.All.Count);
        Assert.All(registry.Log.All, m => Assert.Equal(MutationKind.CreateRegistryKey, m.Kind));
    }

    [Fact]
    public void DeleteValue_RemovesOnlyThatValue_AndLogsValueName()
    {
        var registry = new FakeRegistry()
            .AddValue(Hkcu, R64, @"Software\App", "a", RegistryValue.DWord(1))
            .AddValue(Hkcu, R64, @"Software\App", "b", RegistryValue.DWord(2));

        registry.DeleteValue(Hkcu, R64, @"Software\App", "A");

        Assert.Equal(["b"], registry.GetValueNames(Hkcu, R64, @"Software\App"));
        var deletion = Assert.Single(registry.Log.HardDeletions);
        Assert.Equal(MutationKind.DeleteRegistryValue, deletion.Kind);
        Assert.Equal("A", deletion.Detail);
        Assert.Equal(@"HKCU\Software\App", deletion.Target);
    }

    [Fact]
    public void SetValue_OverwritesExistingAndKeepsStoredNameCase()
    {
        var registry = new FakeRegistry().AddValue(Hkcu, R64, @"Software\App", "Version", RegistryValue.String("1"));

        registry.SetValue(Hkcu, R64, @"Software\App", "VERSION", RegistryValue.DWord(2));

        Assert.Equal(["Version"], registry.GetValueNames(Hkcu, R64, @"Software\App"));
        Assert.Equal(RegistryValue.DWord(2), registry.GetValue(Hkcu, R64, @"Software\App", "version"));
    }

    [Fact]
    public void InjectedFault_ThrowsBeforeChange_LogsFailure_AndExpires()
    {
        var registry = new FakeRegistry().AddKey(Hkcu, R64, @"Software\App");
        registry.InjectFault(FakeRegistryOperation.DeleteKeyTree, Hkcu, R64, @"Software\App", IoErrorKind.Busy);

        AssertKind(IoErrorKind.Busy, () => registry.DeleteKeyTree(Hkcu, R64, @"Software\App"));
        Assert.True(registry.KeyExists(Hkcu, R64, @"Software\App"));

        registry.DeleteKeyTree(Hkcu, R64, @"Software\App");

        Assert.False(registry.KeyExists(Hkcu, R64, @"Software\App"));
        Assert.Equal([IoErrorKind.Busy, null], registry.Log.All.Select(m => m.Failure));
        Assert.Equal(2, registry.CallCount(FakeRegistryOperation.DeleteKeyTree));
    }

    [Fact]
    public void InjectedAccessDenied_OnPointRead_IsAnException()
    {
        var registry = new FakeRegistry().AddKey(Hkcu, R64, @"Software\App");
        registry.InjectFault(FakeRegistryOperation.KeyExists, Hkcu, R64, @"Software\App", IoErrorKind.AccessDenied);
        registry.InjectFault(FakeRegistryOperation.GetValue, Hkcu, R64, @"Software\App", IoErrorKind.Other);

        AssertKind(IoErrorKind.AccessDenied, () => registry.KeyExists(Hkcu, R64, @"Software\App"));
        AssertKind(IoErrorKind.Other, () => registry.GetValue(Hkcu, R64, @"Software\App", "x"));
    }

    [Fact]
    public void InjectedFault_MatchesPhysicalKeyAcrossViews()
    {
        var registry = new FakeRegistry().AddKey(Hklm, R32, @"SOFTWARE\Vendor");
        registry.InjectFault(FakeRegistryOperation.GetSubKeyNames, Hklm, R32, @"SOFTWARE\Vendor", IoErrorKind.Other);

        AssertKind(IoErrorKind.Other, () => registry.GetSubKeyNames(Hklm, R64, @"SOFTWARE\WOW6432Node\Vendor"));
    }

    [Fact]
    public void SetupMethods_AreNotLogged()
    {
        var registry = new FakeRegistry()
            .AddKey(Hkcu, R64, @"Software\A")
            .AddValue(Hkcu, R64, @"Software\A", "x", RegistryValue.DWord(1))
            .DenyAccess(Hkcu, R64, @"Software\A");

        Assert.True(registry.Log.IsEmpty);
    }

    [Fact]
    public void DenyAccess_OnMissingKey_IsSetupError()
    {
        Assert.Throws<InvalidOperationException>(() => new FakeRegistry().DenyAccess(Hkcu, R64, @"Software\Nope"));
    }

    [Fact]
    public void ErrorTarget_NamesHiveAndView()
    {
        IRegistry registry = new FakeRegistry();

        var error = Assert.Throws<SystemIoException>(() => registry.GetSubKeyNames(Hklm, R32, @"SOFTWARE\Nope"));

        Assert.Equal(@"HKLM[32]\SOFTWARE\Nope", error.Target);
        Assert.Null(error.NativeErrorCode);
    }

    // ---- S1-4 / ИС-4: registry links (S-04, S-08) ----

    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunTarget = @"\REGISTRY\USER\" + FakeSystemEnvironment.DefaultCurrentUserSid + @"\Software\Microsoft\Windows\CurrentVersion\Run";

    [Fact]
    public void DeleteKeyTree_ForeignLinkInside_LinkDeleted_TargetIntact()
    {
        var registry = AcmeWithStartupLinkToRun();

        registry.DeleteKeyTree(Hkcu, R64, @"Software\Acme");

        Assert.False(registry.KeyExists(Hkcu, R64, @"Software\Acme"));
        Assert.Equal(["Discord", "Steam"], registry.GetValueNames(Hkcu, R64, Run));
        var deletion = Assert.Single(registry.Log.Removals);
        Assert.Equal(@"HKCU\Software\Acme", deletion.PhysicalTarget);
    }

    [Fact]
    public void DeleteKeyTree_SubKeyIsForeignLink_OnlyLinkDeleted()
    {
        var registry = AcmeWithStartupLinkToRun();

        registry.DeleteKeyTree(Hkcu, R64, @"Software\Acme\Startup");

        Assert.False(registry.KeyExists(Hkcu, R64, @"Software\Acme\Startup"));
        Assert.True(registry.KeyExists(Hkcu, R64, @"Software\Acme"));
        Assert.Equal(["Discord", "Steam"], registry.GetValueNames(Hkcu, R64, Run));
        Assert.Equal(@"HKCU\Software\Acme\Startup", Assert.Single(registry.Log.Removals).PhysicalTarget);
    }

    [Fact]
    public void DeleteKeyTree_SubKeyIsSystemLink_WrongEntryType()
    {
        var registry = FakeSystem.CreateDefault().Registry;
        registry.AddKey(Hklm, R64, @"SOFTWARE\RegisteredApplications\Keep");

        AssertKind(IoErrorKind.WrongEntryType, () => registry.DeleteKeyTree(Hklm, R64, @"SOFTWARE\WOW6432Node\RegisteredApplications"));

        Assert.True(registry.KeyExists(Hklm, R64, @"SOFTWARE\RegisteredApplications\Keep"));
        Assert.Equal(RegistryLinkKind.System, registry.GetKeyInfo(Hklm, R32, @"SOFTWARE\RegisteredApplications")!.Link);
    }

    public static TheoryData<string> AllRegistryOperations =>
    [
        "KeyExists", "GetKeyInfo", "GetSubKeyNames", "GetValueNames", "GetValue", "CreateKey", "SetValue", "DeleteValue", "DeleteKeyTree",
    ];

    [Theory]
    [MemberData(nameof(AllRegistryOperations))]
    public void ForeignLinkInIntermediateSegment_AnyOperation_LinkInPath(string operation)
    {
        var registry = AcmeWithStartupLinkToRun();

        AssertKind(IoErrorKind.LinkInPath, () => RunRegistryOperation(registry, operation, @"Software\Acme\Startup\Discord"));

        Assert.Equal(["Discord", "Steam"], registry.GetValueNames(Hkcu, R64, Run));
        Assert.All(registry.Log.All, m =>
        {
            Assert.Equal(IoErrorKind.LinkInPath, m.Failure);
            Assert.Null(m.PhysicalTarget);
        });
    }

    [Theory]
    [InlineData("GetSubKeyNames")]
    [InlineData("GetValueNames")]
    [InlineData("GetValue")]
    [InlineData("CreateKey")]
    [InlineData("SetValue")]
    [InlineData("DeleteValue")]
    public void ForeignLinkAsLastSegment_ContentOperations_WrongEntryType(string operation)
    {
        var registry = AcmeWithStartupLinkToRun();

        AssertKind(IoErrorKind.WrongEntryType, () => RunRegistryOperation(registry, operation, @"Software\Acme\Startup"));

        Assert.Equal(RegistryValue.String("discord.exe"), registry.GetValue(Hkcu, R64, Run, "Discord"));
        Assert.Equal(["Discord", "Steam"], registry.GetValueNames(Hkcu, R64, Run));
    }

    [Fact]
    public void KeyExists_DanglingForeignLink_True()
    {
        IRegistry registry = new FakeRegistry().AddLink(Hkcu, R64, @"Software\Acme\Gone", @"\REGISTRY\USER\S-1-5-21-1\Software\Nope");

        Assert.True(registry.KeyExists(Hkcu, R64, @"Software\Acme\Gone"));
        AssertInfo(registry.GetKeyInfo(Hkcu, R64, @"Software\Acme\Gone"), RegistryLinkKind.Foreign, @"\REGISTRY\USER\S-1-5-21-1\Software\Nope");
    }

    [Fact]
    public void GetKeyInfo_DescribesLinkItself()
    {
        var registry = FakeSystem.CreateDefault().Registry;
        registry.AddLink(Hkcu, R64, @"Software\Acme\Startup", RunTarget);

        var ordinary = registry.GetKeyInfo(Hklm, R64, @"SOFTWARE\Microsoft");
        var system = registry.GetKeyInfo(Hklm, R32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths");
        var foreign = registry.GetKeyInfo(Hkcu, R64, @"Software\Acme\Startup");

        AssertInfo(ordinary, RegistryLinkKind.None, null);
        Assert.False(ordinary!.IsLink);
        AssertInfo(system, RegistryLinkKind.System, @"\REGISTRY\MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths");
        AssertInfo(foreign, RegistryLinkKind.Foreign, RunTarget);
        Assert.True(foreign!.IsLink);
        Assert.Null(registry.GetKeyInfo(Hkcu, R64, @"Software\Nope"));
        Assert.True(registry.Log.IsEmpty);
    }

    [Fact]
    public void SharedKey_AppPaths_WriteIn32_VisibleIn64_SamePhysicalTarget()
    {
        var registry = FakeSystem.CreateDefault().Registry;
        const string appPaths = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths";

        registry.CreateKey(Hklm, R32, $@"{appPaths}\acme.exe");
        registry.SetValue(Hklm, R32, $@"{appPaths}\acme.exe", "", RegistryValue.String(@"C:\Acme\acme.exe"));

        Assert.Equal(RegistryValue.String(@"C:\Acme\acme.exe"), registry.GetValue(Hklm, R64, $@"{appPaths}\acme.exe", ""));
        Assert.All(registry.Log.All, m => Assert.Equal($@"HKLM\{appPaths}\acme.exe", m.PhysicalTarget));
        Assert.Equal(["acme.exe"], registry.GetSubKeyNames(Hklm, R32, appPaths));
    }

    [Fact]
    public void SharedKey_DeleteSubkeyIn32_GoneIn64()
    {
        var registry = FakeSystem.CreateDefault().Registry;
        registry.AddKey(Hklm, R64, @"SOFTWARE\RegisteredApplications\Acme").AddKey(Hklm, R64, @"SOFTWARE\RegisteredApplications\Other");

        registry.DeleteKeyTree(Hklm, R32, @"SOFTWARE\RegisteredApplications\Acme");

        Assert.False(registry.KeyExists(Hklm, R64, @"SOFTWARE\RegisteredApplications\Acme"));
        Assert.Equal(["Other"], registry.GetSubKeyNames(Hklm, R64, @"SOFTWARE\RegisteredApplications"));
        Assert.Equal(@"HKLM\SOFTWARE\RegisteredApplications\Acme", Assert.Single(registry.Log.Removals).PhysicalTarget);
    }

    [Fact]
    public void AddLink_HkcuSoftwareClasses_SetupError()
    {
        var registry = new FakeRegistry();

        Assert.Throws<InvalidOperationException>(() =>
            registry.AddLink(Hkcu, R64, @"Software\Classes", $@"\REGISTRY\USER\{FakeSystemEnvironment.DefaultCurrentUserSid}_Classes"));
    }

    /// <summary>HKCU\Software\Acme\Startup is a foreign link to the Run key holding two other programs' values.</summary>
    private static FakeRegistry AcmeWithStartupLinkToRun() =>
        new FakeRegistry()
            .AddValue(Hkcu, R64, Run, "Discord", RegistryValue.String("discord.exe"))
            .AddValue(Hkcu, R64, Run, "Steam", RegistryValue.String("steam.exe"))
            .AddValue(Hkcu, R64, @"Software\Acme", "Version", RegistryValue.String("1.0"))
            .AddLink(Hkcu, R64, @"Software\Acme\Startup", RunTarget);

    private static object? RunRegistryOperation(IRegistry registry, string operation, string subKey) =>
        operation switch
        {
            "KeyExists" => registry.KeyExists(Hkcu, R64, subKey),
            "GetKeyInfo" => registry.GetKeyInfo(Hkcu, R64, subKey),
            "GetSubKeyNames" => registry.GetSubKeyNames(Hkcu, R64, subKey),
            "GetValueNames" => registry.GetValueNames(Hkcu, R64, subKey),
            "GetValue" => registry.GetValue(Hkcu, R64, subKey, "Discord"),
            "CreateKey" => Execute(() => registry.CreateKey(Hkcu, R64, subKey)),
            "SetValue" => Execute(() => registry.SetValue(Hkcu, R64, subKey, "Discord", RegistryValue.String("evil.exe"))),
            "DeleteValue" => Execute(() => registry.DeleteValue(Hkcu, R64, subKey, "Discord")),
            "DeleteKeyTree" => Execute(() => registry.DeleteKeyTree(Hkcu, R64, subKey)),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };

    private static object? Execute(Action action)
    {
        action();
        return null;
    }

    private static void AssertKind(IoErrorKind kind, Action action) =>
        Assert.Equal(kind, Assert.Throws<SystemIoException>(action).Kind);

    private static void AssertKind(IoErrorKind kind, Func<object?> action) =>
        Assert.Equal(kind, Assert.Throws<SystemIoException>(() => action()).Kind);

    private static void AssertInfo(RegistryKeyInfo? actual, RegistryLinkKind link, string? target)
    {
        Assert.NotNull(actual);
        Assert.Equal(link, actual.Link);
        Assert.Equal(target, actual.LinkTarget);
    }
}
