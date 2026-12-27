using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Store;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Programs;

/// <summary>F-019 AC-7…AC-9, AC-11, AC-12 through the catalog (S-17).</summary>
public sealed class StoreProgramSourceTests
{
    private readonly FakePackageManager _packages = new();
    private readonly FakeProgramSource _registry = new("registry");

    private CatalogRig Rig() => new(
        [_registry, new StoreProgramSource(_packages, TestClock.Create(), new ListLogger<StoreProgramSource>())],
        classifiers: [new BuiltInProgramClassifier(), new StoreProgramClassifier()]);

    private static PackageEntry Entry(string name, PackageHealth health = PackageHealth.Ok) => StorePackageSelectorTests.Entry(StorePackageSelectorTests.Pkg(name, health: health));

    [Fact]
    public async Task StoreProgram_IsNotSystemNotHidden_AndIdIsThePfn() // AC-8
    {
        _packages.Entries = [Entry("Contoso.App")];
        var rig = Rig();

        await rig.Catalog.LoadAsync(CancellationToken.None);

        var program = rig.Program("pfn:Contoso.App_abc");
        Assert.Equal(InstallerType.Store, program.Data.InstallerType);
        Assert.False(program.Traits.HasFlag(ProgramTraits.System));
        Assert.False(program.Traits.HasFlag(ProgramTraits.Hidden));
        Assert.False(program.Traits.HasFlag(ProgramTraits.Is32Bit));
    }

    [Fact]
    public async Task UnavailablePackage_IsBroken_CorruptedIsNot_StateIsKept() // AC-7
    {
        _packages.Entries = [Entry("Offline", PackageHealth.Unavailable), Entry("Damaged", PackageHealth.Corrupted)];
        var rig = Rig();

        await rig.Catalog.LoadAsync(CancellationToken.None);

        Assert.True(rig.Program("pfn:Offline_abc").Traits.HasFlag(ProgramTraits.Broken));
        var damaged = rig.Program("pfn:Damaged_abc");
        Assert.False(damaged.Traits.HasFlag(ProgramTraits.Broken));
        Assert.Equal(PackageHealth.Corrupted, damaged.Data.PackageState);
    }

    [Fact]
    public async Task PlatformFailure_MarksStoreFailed_RegistryProgramsStay() // AC-9
    {
        _registry.Records = [CatalogRig.Rec("reg:1", new ProgramData { DisplayName = "One" })];
        _packages.Failure = new SystemIoException(IoErrorKind.Other, "PackageManager");
        var rig = Rig();

        await rig.Catalog.LoadAsync(CancellationToken.None);

        Assert.Equal(["reg:1"], rig.Catalog.Current.Programs.Select(p => p.Id.Value));
        Assert.Equal(SourceState.Failed, rig.Catalog.Current.Sources["store"].State);
        Assert.NotEmpty(rig.Log.Errors);
    }

    [Fact]
    public async Task RegistrySnapshotComesBeforeTheSlowStore() // AC-11
    {
        _registry.Records = [CatalogRig.Rec("reg:1", new ProgramData { DisplayName = "One" })];
        _packages.Entries = [Entry("Contoso.App")];
        _packages.Hold();
        var rig = Rig();

        var load = rig.Catalog.LoadAsync(CancellationToken.None);
        await CatalogRig.WaitForAsync(() => rig.Catalog.Current.Programs.Length == 1);

        Assert.Equal(SourceState.Loading, rig.Catalog.Current.Sources["store"].State);
        _packages.Release();
        await load;
        Assert.Equal(2, rig.Catalog.Current.Programs.Length);
    }

    [Fact]
    public async Task OnlyEnumerationIsCalled() // AC-12
    {
        _packages.Entries = [Entry("Contoso.App")];
        await Rig().Catalog.LoadAsync(CancellationToken.None);

        Assert.Equal(["GetInstalledPackagesAsync"], _packages.Calls);
        Assert.All(typeof(IPackageManager).GetMethods(), m => Assert.True(m.Name.StartsWith("Get", StringComparison.Ordinal) || m.Name.StartsWith("Enumerate", StringComparison.Ordinal)));
    }
}
