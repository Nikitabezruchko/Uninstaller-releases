using System.Collections.Immutable;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Registry;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Programs;

/// <summary>F-017 FR-3…FR-5 through the registry source (merge keys) and the merger.</summary>
public sealed class ProgramMergerTests
{
    private const string Code = "{AAAAAAAA-1111-2222-3333-444444444444}";

    private readonly FakeRegistry _registry = new();

    private async Task<ImmutableArray<InstalledProgram>> MergedAsync()
    {
        var reader = new RegistryUninstallReader(_registry, TestClock.Create(), new ListLogger<RegistryUninstallReader>());
        var result = await new RegistryProgramSource(reader).ReadAsync(CancellationToken.None);
        return ProgramMerger.Merge(result.Records);
    }

    [Fact]
    public async Task SameProductCode_InTwoViews_MergesIntoOneProgram() // AC-1
    {
        UninstallKeyBuilder.Machine64(_registry, Code).Text("DisplayName", "Msi App").Text("UninstallString", "MsiExec.exe /X" + Code).Number("WindowsInstaller", 1);
        UninstallKeyBuilder.Machine32(_registry, Code).Text("InstallLocation", @"C:\Apps\Msi").Text("UninstallString", "MsiExec.exe /X" + Code).Number("WindowsInstaller", 1);

        var program = Assert.Single(await MergedAsync());

        Assert.Equal("Msi App", program.DisplayName);
        Assert.Equal(@"C:\Apps\Msi", program.Data.InstallLocation?.Value);
        Assert.Equal($"reg:HKLM:64:{Code}", program.Id.Value);
        Assert.Equal(2, program.LinkedKeys.Length);
        Assert.Equal(Code, program.Data.ProductCode);
    }

    [Fact]
    public async Task SystemComponentOnSecondaryRecord_MakesMergedProgramNoLeftoverSearch() // S1-1, F-017 AC-9
    {
        UninstallKeyBuilder.Machine64(_registry, Code).Program("Msi").Number("WindowsInstaller", 1);
        UninstallKeyBuilder.Machine32(_registry, Code).Program("Msi").Number("WindowsInstaller", 1).Number("SystemComponent", 1);
        var reader = new RegistryUninstallReader(_registry, TestClock.Create(), new ListLogger<RegistryUninstallReader>());
        var checker = new InstallPathChecker(
            new Core.Paths.PathNormalizer(new FakeSystemEnvironment(), new FakeFileSystem()), new FakeSystemEnvironment(), new FakeFileSystem(), new ListLogger<InstallPathChecker>());
        var catalog = new ProgramCatalog([new RegistryProgramSource(reader)], [], [new BuiltInProgramClassifier()], checker, TestClock.Create(), new ListLogger<ProgramCatalog>());

        await catalog.LoadAsync(CancellationToken.None);

        var program = Assert.Single(catalog.Current.Programs);
        Assert.True(program.Traits.HasFlag(ProgramTraits.Hidden | ProgramTraits.NoLeftoverSearch));
        Assert.False(program.Traits.HasFlag(ProgramTraits.System));
    }

    [Fact]
    public async Task SameNameWithoutProductCode_StaysTwoPrograms() // AC-2
    {
        UninstallKeyBuilder.Machine64(_registry, "Foo").Program("Foo 1.0");
        UninstallKeyBuilder.User(_registry, "Foo").Program("Foo 1.0");

        var programs = await MergedAsync();

        Assert.Equal(["reg:HKCU:64:Foo", "reg:HKLM:64:Foo"], programs.Select(p => p.Id.Value));
    }

    [Fact]
    public async Task GuidKeyWithoutWindowsInstallerFlag_IsNotMerged()
    {
        UninstallKeyBuilder.Machine64(_registry, Code).Program("A").Number("WindowsInstaller", 0);
        UninstallKeyBuilder.Machine32(_registry, Code).Program("A").Number("WindowsInstaller", 0);

        Assert.Equal(2, (await MergedAsync()).Length);
    }

    [Fact]
    public void RegistryAndStoreRecordsWithoutSharedKey_AreNotMerged() // AC-3
    {
        var registry = Record("reg:HKLM:64:Spotify", null, "Spotify", 0);
        var store = Record("pfn:SpotifyAB.Spotify_1", null, "Spotify", 0);

        Assert.Equal(2, ProgramMerger.Merge([registry, store]).Length);
    }

    [Fact]
    public void ExplicitSharedKey_MergesAcrossSources_PrimaryByPriority()
    {
        var store = Record("pfn:P_1", "pfn:P_1", null, 5) with { SourceId = "store" };
        var game = Record("game:steam:1", "pfn:P_1", "Game", 1) with { SourceId = "steam" };

        var program = Assert.Single(ProgramMerger.Merge([store, game]));

        Assert.Equal("game:steam:1", program.Id.Value);
        Assert.Equal("Game", program.DisplayName);
    }

    [Fact]
    public void Registrations_KeepEveryRecordInPriorityOrder_SingleRecordHasItsData() // P-07/P-08 safety O-2
    {
        var low = Record("reg:HKLM:32:X", "msi:X", "X", 1) with { Data = new ProgramData { DisplayName = "X", InstallLocation = new RegText(@"C:\X86", false) } };
        var high = Record("reg:HKLM:64:X", "msi:X", "X", 0) with { Data = new ProgramData { DisplayName = "X", InstallLocation = new RegText(@"C:\X64", false) } };
        var single = Record("reg:HKLM:64:Y", null, "Y", 0);

        var programs = ProgramMerger.Merge([low, high, single]);

        var merged = programs.Single(p => p.Id.Value == "reg:HKLM:64:X");
        Assert.Equal([high.Data, low.Data], merged.Registrations);
        Assert.Equal(@"C:\X64", merged.Data.InstallLocation?.Value);
        Assert.Equal([single.Data], programs.Single(p => p.Id.Value == "reg:HKLM:64:Y").Registrations);
        Assert.NotEqual(merged, merged with { Registrations = [high.Data] });
    }

    [Fact]
    public void NameFallsBackToKeyNameThenId()
    {
        var named = Record("reg:HKLM:64:K", null, null, 0, keyName: "K_is1");
        var bare = Record("reg:HKLM:64:Z", null, null, 0);

        var programs = ProgramMerger.Merge([named, bare]);

        Assert.Equal("K_is1", programs.Single(p => p.Id.Value.EndsWith(":K", StringComparison.Ordinal)).DisplayName);
        Assert.Equal("reg:HKLM:64:Z", programs.Single(p => p.Id.Value.EndsWith(":Z", StringComparison.Ordinal)).DisplayName);
    }

    private static ProgramRecord Record(string id, string? mergeKey, string? name, int priority, string? keyName = null) =>
        new(new ProgramId(id), "registry", mergeKey, priority, new ProgramData { DisplayName = name, KeyName = keyName }, [id]);
}
