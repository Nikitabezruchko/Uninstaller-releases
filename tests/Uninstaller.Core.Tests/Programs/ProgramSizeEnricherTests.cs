using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Size;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Programs;

/// <summary>F-020 AC-1, AC-10…AC-13, AC-15, AC-17 through the catalog (S-17).</summary>
public sealed class ProgramSizeEnricherTests
{
    private readonly FakeSystem _system = FakeSystem.CreateDefault("u");
    private readonly RecordingFileSystem _fs;
    private readonly FakeProgramSource _registry = new("registry");
    private readonly ListLogger<ProgramSizeEnricher> _log = new();
    private readonly ProgramSizeEnricher _enricher;
    private readonly CatalogRig _rig;

    public ProgramSizeEnricherTests()
    {
        _fs = new RecordingFileSystem(_system.FileSystem);
        var normalizer = new PathNormalizer(_system.Environment, _fs);
        var checker = new InstallPathChecker(normalizer, _system.Environment, _fs, new ListLogger<InstallPathChecker>());
        _enricher = new ProgramSizeEnricher(
            checker, new SizeFolderResolver(normalizer, _system.Environment, _fs), new FolderSizeCalculator(_fs, _log), TestClock.Create(), _log,
            TimeSpan.FromMilliseconds(500));
        _rig = new CatalogRig([_registry], [_enricher], system: _system, fileSystem: _fs);
    }

    private static ProgramRecord Prog(string id, string? folder, long? sizeBytes = null, InstallerType type = InstallerType.Unknown) =>
        CatalogRig.Rec(id, new ProgramData { DisplayName = id, InstallLocation = folder is null ? null : new RegText(folder, false), SizeBytes = sizeBytes, InstallerType = type });

    private void Folder(string path, int files = 1)
    {
        for (var i = 0; i < files; i++)
        {
            _system.FileSystem.AddSizedFile($@"{path}\f{i}.bin", 100);
        }
    }

    [Fact]
    public async Task EstimatedSize_IsKept_AndTheFolderIsNotWalked() // AC-1
    {
        Folder(@"C:\Apps\Foo");
        _registry.Records = [Prog("reg:Foo", @"C:\Apps\Foo", sizeBytes: 1024L * 1024)];

        await _rig.Catalog.LoadAsync(CancellationToken.None);

        Assert.Equal((1048576L, SizeState.None), (_rig.Program("reg:Foo").Data.SizeBytes, _rig.Program("reg:Foo").Data.SizeState));
        Assert.Empty(_fs.PathsOf("EnumerateDirectory"));
    }

    [Fact]
    public async Task ListComesFirst_CalculatingWhileTheWalkIsBlocked_ThenExactSize() // AC-10
    {
        Folder(@"C:\Apps\Foo", 3);
        _registry.Records = [Prog("reg:Foo", @"C:\Apps\Foo")];
        _fs.Hold();

        var load = _rig.Catalog.LoadAsync(CancellationToken.None);
        await CatalogRig.WaitForAsync(() => _fs.PathsOf("EnumerateDirectory").Count > 0);

        var waiting = _rig.Program("reg:Foo").Data;
        Assert.Equal((SizeState.Calculating, (long?)null), (waiting.SizeState, waiting.SizeBytes));
        _fs.Release();
        await load;
        var done = _rig.Program("reg:Foo").Data;
        Assert.Equal((SizeState.Exact, 300L), (done.SizeState, done.SizeBytes));
    }

    [Fact]
    public async Task TwentyPrograms_ArePublishedInPortions_AllSizesArrive() // AC-11
    {
        var records = new List<ProgramRecord>();
        for (var i = 0; i < 20; i++)
        {
            Folder($@"C:\Apps\P{i}");
            records.Add(Prog($"reg:P{i}", $@"C:\Apps\P{i}"));
        }

        _registry.Records = records;
        var watch = System.Diagnostics.Stopwatch.StartNew();

        await _rig.Catalog.LoadAsync(CancellationToken.None);

        var withSizes = _rig.Events.Count(e => e.Diff.Changed.Any(id => _rig.Catalog.Current.Find(id)!.Data.SizeState == SizeState.Exact));
        Assert.True(withSizes <= Math.Ceiling(watch.Elapsed.TotalMilliseconds / 500) + 1, $"{withSizes} publications in {watch.Elapsed}");
        Assert.Equal(20, _rig.Catalog.Current.Programs.Count(p => p.Data is { SizeState: SizeState.Exact, SizeBytes: 100 }));
    }

    [Fact]
    public async Task AtMostTwoFoldersAreWalkedAtOnce() // AC-12
    {
        var records = new List<ProgramRecord>();
        for (var i = 0; i < 10; i++)
        {
            Folder($@"C:\Apps\P{i}");
            records.Add(Prog($"reg:P{i}", $@"C:\Apps\P{i}"));
        }

        _registry.Records = records;
        _fs.OnEnumerate = _ => Thread.Sleep(15); // keep the walks overlapping

        await _rig.Catalog.LoadAsync(CancellationToken.None);

        Assert.InRange(_fs.PeakConcurrentEnumerations, 1, 2);
        Assert.Equal(10, _rig.Catalog.Current.Programs.Count(p => p.Data.SizeState == SizeState.Exact));
    }

    [Fact]
    public async Task SecondLoad_DoesNotWalkAnUnchangedFolder_ButWalksANewOne() // AC-13
    {
        Folder(@"C:\Apps\A");
        Folder(@"C:\Apps\B", 2);
        _registry.Records = [Prog("reg:A", @"C:\Apps\A")];
        await _rig.Catalog.LoadAsync(CancellationToken.None);
        var walkedA = _fs.PathsOf("EnumerateDirectory").Count(p => p.Equals(@"C:\Apps\A", StringComparison.OrdinalIgnoreCase));

        _registry.Records = [Prog("reg:A", @"C:\Apps\A"), Prog("reg:B", @"C:\Apps\B")];
        await _rig.Catalog.LoadAsync(CancellationToken.None);

        Assert.Equal(1, walkedA);
        Assert.Equal(walkedA, _fs.PathsOf("EnumerateDirectory").Count(p => p.Equals(@"C:\Apps\A", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(100L, _rig.Program("reg:A").Data.SizeBytes);
        Assert.Equal(200L, _rig.Program("reg:B").Data.SizeBytes);
    }

    [Fact]
    public async Task FailingFolder_IsUnknown_OthersAreMeasured_ErrorIsLogged() // AC-15
    {
        Folder(@"C:\Apps\A");
        Folder(@"C:\Apps\Bad");
        Folder(@"C:\Apps\C");
        _registry.Records = [Prog("reg:A", @"C:\Apps\A"), Prog("reg:Bad", @"C:\Apps\Bad"), Prog("reg:C", @"C:\Apps\C")];
        _fs.OnEnumerate = path =>
        {
            if (path.EndsWith("Bad", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("disk exploded");
            }
        };

        await _rig.Catalog.LoadAsync(CancellationToken.None);

        var bad = _rig.Program("reg:Bad").Data;
        Assert.Equal((SizeState.None, (long?)null), (bad.SizeState, bad.SizeBytes));
        Assert.Equal(100, _rig.Program("reg:A").Data.SizeBytes);
        Assert.Equal(100, _rig.Program("reg:C").Data.SizeBytes);
        Assert.Contains(_log.Errors, e => e.Exception?.Message == "disk exploded");
    }

    [Fact]
    public async Task StoreFolderInWindowsApps_IsMeasured() // AC-17
    {
        Folder(@"C:\Program Files\WindowsApps\Contoso.App_1.0.0.0_x64__abc", 2);
        _registry.Records = [Prog("pfn:Contoso", @"C:\Program Files\WindowsApps\Contoso.App_1.0.0.0_x64__abc", type: InstallerType.Store)];

        await _rig.Catalog.LoadAsync(CancellationToken.None);

        Assert.Equal((200L, SizeState.Exact), (_rig.Program("pfn:Contoso").Data.SizeBytes, _rig.Program("pfn:Contoso").Data.SizeState));
    }

    [Fact]
    public async Task AnotherProgramsFolderInside_IsNotPartOfTheSize() // AC-8 at the enricher level
    {
        Folder(@"C:\Steam", 1);
        Folder(@"C:\Steam\steamapps\common\Game", 5);
        _registry.Records = [Prog("reg:Steam", @"C:\Steam"), Prog("reg:Game", @"C:\Steam\steamapps\common\Game")];

        await _rig.Catalog.LoadAsync(CancellationToken.None);

        Assert.Equal(100, _rig.Program("reg:Steam").Data.SizeBytes);
        Assert.Equal(500, _rig.Program("reg:Game").Data.SizeBytes);
    }

    [Fact]
    public async Task CancellationDuringTheWalk_EndsTheLoadWithOperationCanceled() // AC-14
    {
        for (var i = 0; i < 5; i++)
        {
            Folder($@"C:\Apps\P{i}\sub");
        }

        _registry.Records = [.. Enumerable.Range(0, 5).Select(i => Prog($"reg:P{i}", $@"C:\Apps\P{i}"))];
        using var cts = new CancellationTokenSource();
        _fs.OnEnumerate = _ => cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _rig.Catalog.LoadAsync(cts.Token));

        Assert.Empty(_log.Errors);
    }
}
