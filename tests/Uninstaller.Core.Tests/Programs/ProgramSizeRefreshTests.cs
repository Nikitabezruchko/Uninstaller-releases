using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Size;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Programs;

/// <summary>P-97: a size measured while a program was being installed must not survive the arrival of the real one.</summary>
public sealed class ProgramSizeRefreshTests
{
    private const string GameFolder = @"C:\Games\Alpha";

    private readonly FakeSystem _system = FakeSystem.CreateDefault("u");
    private readonly FakeProgramSource _registry = new("registry");
    private readonly FakeProgramSource _launcher = new("launcher:steam");
    private readonly CatalogRig _rig;

    public ProgramSizeRefreshTests()
    {
        var fs = new RecordingFileSystem(_system.FileSystem);
        var normalizer = new PathNormalizer(_system.Environment, fs);
        var checker = new InstallPathChecker(normalizer, _system.Environment, fs, new ListLogger<InstallPathChecker>());
        var enricher = new ProgramSizeEnricher(
            checker, new SizeFolderResolver(normalizer, _system.Environment, fs), new FolderSizeCalculator(fs, new ListLogger<FolderSizeCalculator>()),
            TestClock.Create(), new ListLogger<ProgramSizeEnricher>(), TimeSpan.FromMilliseconds(5));
        _system.FileSystem.AddDirectory(GameFolder);
        _rig = new CatalogRig([_registry, _launcher], [enricher], system: _system, fileSystem: fs);
    }

    private static ProgramRecord Entry(long? size = null) =>
        CatalogRig.Rec("reg:Alpha", new ProgramData { DisplayName = "Alpha", InstallLocation = new RegText(GameFolder, false), SizeBytes = size });

    private ProgramData Alpha => _rig.Program("reg:Alpha").Data;

    private Task LoadAsync() => _rig.Catalog.LoadAsync(CancellationToken.None);

    [Fact]
    public async Task EmptyFolder_IsUnknownSize_NotZero_AndIsMeasuredAgain()
    {
        _registry.Records = [Entry()];
        await LoadAsync();
        Assert.Equal(((long?)null, SizeState.None), (Alpha.SizeBytes, Alpha.SizeState));

        _system.FileSystem.AddSizedFile(GameFolder + @"\a.bin", 700);
        await LoadAsync();

        Assert.Equal(700L, Alpha.SizeBytes);
    }

    [Fact]
    public async Task SizeOfTheLauncher_ReplacesTheOneMeasuredDuringInstallation()
    {
        _system.FileSystem.AddSizedFile(GameFolder + @"\part.bin", 100);
        _registry.Records = [Entry()];
        await LoadAsync();
        Assert.Equal(100L, Alpha.SizeBytes);

        _launcher.Records =
        [
            CatalogRig.Rec("steam:1", new ProgramData { DisplayName = "Alpha", SizeBytes = 5000 }, source: "launcher:steam")
                with { Priority = 10, MergeWith = [new ProgramId("reg:Alpha")] },
        ];
        await LoadAsync();

        Assert.Equal((5000L, SizeState.None), (Alpha.SizeBytes, Alpha.SizeState));
    }

    [Fact]
    public async Task EstimatedSize_WrittenAfterTheFirstMeasurement_Wins()
    {
        _system.FileSystem.AddSizedFile(GameFolder + @"\part.bin", 100);
        _registry.Records = [Entry()];
        await LoadAsync();

        _registry.Records = [Entry(size: 9000)];
        await LoadAsync();

        Assert.Equal((9000L, SizeState.None), (Alpha.SizeBytes, Alpha.SizeState));
    }

    [Fact]
    public async Task ForgottenMeasurements_AreTakenAgain_OthersAreReused()
    {
        _system.FileSystem.AddSizedFile(GameFolder + @"\part.bin", 100);
        _registry.Records = [Entry()];
        await LoadAsync();
        _system.FileSystem.AddSizedFile(GameFolder + @"\rest.bin", 900);

        await LoadAsync();
        Assert.Equal(100L, Alpha.SizeBytes); // F-020 FR-8: an unchanged folder is not measured again

        _rig.Catalog.ForgetMeasurements();
        await LoadAsync();
        Assert.Equal(1000L, Alpha.SizeBytes);
    }

    [Fact]
    public async Task ForgottenMeasurement_StaysVisible_UntilTheNewOneArrives()
    {
        _system.FileSystem.AddSizedFile(GameFolder + @"\part.bin", 100);
        _registry.Records = [Entry()];
        await LoadAsync();
        _system.FileSystem.AddSizedFile(GameFolder + @"\rest.bin", 900);
        _rig.Events.Clear();

        _rig.Catalog.ForgetMeasurements();
        await LoadAsync();

        // P-103: a row without a size leaves "Large" for the time of the refresh.
        var seen = _rig.Events.Select(e => e.Snapshot.Find(new ProgramId("reg:Alpha"))!.Data).ToList();
        Assert.All(seen, d => Assert.True(d.SizeState != SizeState.Calculating && d.SizeBytes is not null));
        Assert.Equal(1000L, Alpha.SizeBytes);
    }

    [Fact]
    public async Task ForgottenMeasurement_OfAFolderThatIsNowEmpty_BecomesUnknown()
    {
        _system.FileSystem.AddSizedFile(GameFolder + @"\part.bin", 100);
        _registry.Records = [Entry()];
        await LoadAsync();
        _system.FileSystem.RemoveByAnotherProcess(GameFolder + @"\part.bin");

        _rig.Catalog.ForgetMeasurements();
        await LoadAsync();
        Assert.Equal(((long?)null, SizeState.None), (Alpha.SizeBytes, Alpha.SizeState));

        await LoadAsync(); // the old size does not come back
        Assert.Null(Alpha.SizeBytes);
    }
}
