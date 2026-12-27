using System.Diagnostics;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Registry;
using Uninstaller.Core.Programs.Size;
using Uninstaller.Core.Programs.Store;
using Uninstaller.Core.Tests.Programs;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests;

/// <summary>Timing limits of P-07/P-08 (F-016 AC-22, F-017 AC-24, F-019 AC-13, F-020 AC-19). Best of N runs, limits as in the specs.</summary>
[Collection(PerformanceCollection.Name)]
[Trait("Category", "Performance")]
public sealed class ProgramsPerformanceTests
{
    private static async Task<long> BestOfAsync(int runs, Func<Task> action)
    {
        var best = long.MaxValue;
        for (var i = 0; i < runs; i++)
        {
            var watch = Stopwatch.StartNew();
            await action();
            best = Math.Min(best, watch.ElapsedMilliseconds);
        }

        return best;
    }

    [Fact]
    public async Task TwoThousandRecords_AreMergedAndClassifiedFast() // F-017 AC-24
    {
        var system = FakeSystem.CreateDefault("u");
        var source = new FakeProgramSource("registry")
        {
            Records = [.. Enumerable.Range(0, 2000).Select(i =>
                new ProgramRecord(new ProgramId($"reg:{i:D4}"), "registry", null, 0, new ProgramData { DisplayName = $"Program {i}", KeyName = $"{i}" }, [$"reg:{i:D4}"]))],
        };
        var checker = new InstallPathChecker(new PathNormalizer(system.Environment, system.FileSystem), system.Environment, system.FileSystem, new ListLogger<InstallPathChecker>());
        var catalog = new ProgramCatalog([source], [], [new BuiltInProgramClassifier()], checker, TestClock.Create(), new ListLogger<ProgramCatalog>());
        await catalog.LoadAsync(CancellationToken.None); // warm-up (JIT)

        var best = await BestOfAsync(5, () => catalog.LoadAsync(CancellationToken.None));

        Assert.Equal(2000, catalog.Current.Programs.Length);
        Assert.True(best <= 100, $"best of 5 loads took {best} ms");
    }

    [Fact]
    public async Task TwoThousandEntries_AreReadFast() // F-016 AC-22
    {
        var time = TestClock.Create();
        var registry = new FakeRegistry(time: time);
        for (var i = 0; i < 2000; i++)
        {
            UninstallKeyBuilder.Machine64(registry, $"App{i:D4}").Program($"Program {i}").Text("Publisher", "P").Text("DisplayVersion", "1.0");
        }

        var reader = new RegistryUninstallReader(registry, time, new ListLogger<RegistryUninstallReader>());
        await reader.ReadAsync(CancellationToken.None); // warm-up (JIT)
        RegistryUninstallResult? result = null;

        var best = await BestOfAsync(5, async () => result = await reader.ReadAsync(CancellationToken.None));

        Assert.Equal(2000, result!.Entries.Length);
        Assert.True(best <= 200, $"best of 5 took {best} ms");
    }

    [Fact]
    public void ThousandPackages_AreSelectedFast() // F-019 AC-13
    {
        var log = new ListLogger<StoreProgramSource>();
        var entries = Enumerable.Range(0, 1000)
            .Select(i => StorePackageSelectorTests.Entry(StorePackageSelectorTests.Pkg("App" + i, kind: i % 3 == 0 ? PackageKind.Framework : PackageKind.Main))).ToList();
        StorePackageSelector.Select(entries, TimeZoneInfo.Utc, log); // warm-up

        var best = long.MaxValue;
        for (var i = 0; i < 5; i++)
        {
            var watch = Stopwatch.StartNew();
            StorePackageSelector.Select(entries, TimeZoneInfo.Utc, log);
            best = Math.Min(best, watch.ElapsedMilliseconds);
        }

        Assert.True(best <= 100, $"best of 5 took {best} ms");
    }

    [Fact]
    public void HundredFoldersOfThousandFiles_AreCountedWithinASecond() // F-020 AC-19
    {
        var system = FakeSystem.CreateDefault("u");
        for (var i = 0; i < 100; i++)
        {
            for (var j = 0; j < 1000; j++)
            {
                system.FileSystem.AddSizedFile($@"C:\Apps\F{i}\f{j}.bin", 1);
            }
        }

        var normalizer = new PathNormalizer(system.Environment, system.FileSystem);
        var calculator = new FolderSizeCalculator(system.FileSystem, new ListLogger<PerformanceCollection>());
        var roots = Enumerable.Range(0, 100).Select(i => normalizer.Normalize($@"C:\Apps\F{i}", PathInputKind.Literal).Value!).ToList();
        var noSkips = new HashSet<string>();
        var best = long.MaxValue;
        for (var run = 0; run < 3; run++)
        {
            var watch = Stopwatch.StartNew();
            foreach (var root in roots)
            {
                Assert.Equal(1000, calculator.Calculate(root, noSkips, CancellationToken.None)!.Bytes);
            }

            best = Math.Min(best, watch.ElapsedMilliseconds);
        }

        Assert.True(best <= 1000, $"best of 3 took {best} ms");
    }
}
