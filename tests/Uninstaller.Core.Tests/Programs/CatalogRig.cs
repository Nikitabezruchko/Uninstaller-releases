using System.Collections.Concurrent;
using System.Diagnostics;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Programs;

/// <summary>A catalog on the fake system plus the published events, for the enricher/source tests of P-08.</summary>
internal sealed class CatalogRig
{
    public CatalogRig(IEnumerable<IProgramSource>? sources = null, IEnumerable<IProgramEnricher>? enrichers = null, IEnumerable<IProgramClassifier>? classifiers = null, FakeSystem? system = null, IFileSystem? fileSystem = null)
    {
        System = system ?? FakeSystem.CreateDefault("u");
        var fs = fileSystem ?? System.FileSystem;
        var checker = new InstallPathChecker(new PathNormalizer(System.Environment, fs), System.Environment, fs, new ListLogger<InstallPathChecker>());
        Catalog = new ProgramCatalog(sources ?? [], enrichers ?? [], classifiers ?? [new BuiltInProgramClassifier()], checker, TestClock.Create(), Log);
        Catalog.Changed += (_, e) => Events.Enqueue(e);
    }

    public FakeSystem System { get; }

    public ProgramCatalog Catalog { get; }

    public ListLogger<ProgramCatalog> Log { get; } = new();

    public ConcurrentQueue<CatalogChangedEventArgs> Events { get; } = new();

    public static ProgramRecord Rec(string id, ProgramData data, string source = "registry", string? mergeKey = null) =>
        new(new ProgramId(id), source, mergeKey, 0, data with { KeyName = data.KeyName ?? id }, [id]);

    public static async Task WaitForAsync(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "Timed out waiting for the condition.");
            await Task.Delay(5);
        }
    }

    public InstalledProgram Program(string id) => Catalog.Current.Find(new ProgramId(id)) ?? throw new InvalidOperationException($"No program {id}.");
}
