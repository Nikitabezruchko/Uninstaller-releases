using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Store;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Programs;

/// <summary>P-08 safety T-5: how the aggregated PathState looks when the Store classifier says Unavailable and the built-in check says NotVerified.</summary>
public sealed class StoreBrokenAggregationTests
{
    [Fact]
    public async Task UnavailableStorePackage_OnAnOfflineVolume_AggregatesToMissingAndBroken()
    {
        var system = FakeSystem.CreateDefault("u"); // E: is not mounted: the built-in check of E:\... is NotVerified
        var data = new ProgramData
        {
            DisplayName = "Offline Store App",
            InstallerType = InstallerType.Store,
            PackageState = PackageHealth.Unavailable,
            InstallLocation = new RegText(@"E:\Apps\Offline_1.0_x64__abc", false),
        };
        var source = new FakeProgramSource("store") { Records = [new ProgramRecord(new ProgramId("pfn:Offline_abc"), "store", null, 0, data, [])] };
        var checker = new InstallPathChecker(new PathNormalizer(system.Environment, system.FileSystem), system.Environment, system.FileSystem, new ListLogger<InstallPathChecker>());
        Assert.Equal(InstallPathState.NotVerified, checker.CreateSession().Check(data)); // precondition: the built-in alone says "not verified"
        var catalog = new ProgramCatalog([source], [], [new BuiltInProgramClassifier(), new StoreProgramClassifier()], checker, TestClock.Create(), new ListLogger<ProgramCatalog>());

        await catalog.LoadAsync(CancellationToken.None);

        // Deliberate (safety-1 T-5): Missing > NotVerified in the max aggregation; the package state is the stronger, direct evidence (F-019 FR-7).
        // F-056 must re-check before removing anything (safety-1 O-3/O-4).
        var program = Assert.Single(catalog.Current.Programs);
        Assert.Equal(InstallPathState.Missing, program.PathState);
        Assert.True(program.Traits.HasFlag(ProgramTraits.Broken));
    }
}
