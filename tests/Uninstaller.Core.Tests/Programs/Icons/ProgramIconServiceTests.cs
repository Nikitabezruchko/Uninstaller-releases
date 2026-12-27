using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Icons;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Programs.Icons;

/// <summary>F-021 FR-4…FR-10, AC-7…AC-15. The extractor is a fake (S-17).</summary>
public sealed class ProgramIconServiceTests
{
    private readonly FakeSystem _system = FakeSystem.CreateDefault("u");
    private readonly FakeIconExtractor _extractor = new();
    private readonly ListLogger<ProgramIconService> _log = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ProgramIconService Create(int capacity = ProgramIconService.DefaultCapacity, int parallelism = 4) =>
        new(new IconSourceResolver(new PathNormalizer(_system.Environment, _system.FileSystem), _system.Environment, _system.FileSystem),
            _extractor, _log, capacity, parallelism);

    private ProgramData Program(string iconPath, int index = 0)
    {
        _system.FileSystem.AddFile(iconPath);
        return new ProgramData { DisplayIcon = new RegText($"{iconPath},{index}", false) };
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "Timed out waiting for the condition.");
            await Task.Delay(5, Ct);
        }
    }

    [Fact]
    public async Task ThreeProgramsWithOneIcon_ExtractOnce() // AC-7
    {
        var service = Create();
        var data = Program(@"C:\Apps\a.exe");

        var results = await Task.WhenAll(service.GetAsync(data, 36, Ct), service.GetAsync(data, 36, Ct), service.GetAsync(data, 36, Ct));

        Assert.All(results, r => Assert.NotNull(r));
        Assert.Single(_extractor.Calls);
        Assert.Equal(new IconCall("file", @"C:\Apps\a.exe", 0, 36, _extractor.Calls[0].ThreadId), _extractor.Calls[0]);
    }

    [Fact]
    public async Task NegativeResult_IsCached() // AC-8
    {
        var data = Program(@"C:\Apps\none.exe", 5);
        _extractor.Returns(@"C:\Apps\none.exe", 5, null);
        var service = Create();

        Assert.Null(await service.GetAsync(data, 36, Ct));
        Assert.Null(await service.GetAsync(data, 36, Ct));

        Assert.Single(_extractor.Calls);
    }

    [Fact]
    public async Task RequestCancelledBeforeItsExtractionStarted_NeverExtracts() // AC-10
    {
        var service = Create(parallelism: 1);
        _extractor.Hold();
        var busy = service.GetAsync(Program(@"C:\Apps\busy.exe"), 36, Ct);
        await WaitForAsync(() => _extractor.Started == 1);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var gone = service.GetAsync(Program(@"C:\Apps\gone.exe"), 36, cts.Token);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gone);
        _extractor.Release();
        await busy;
        await Task.Delay(50, Ct); // a wrongly queued extraction would have started by now

        Assert.Equal([@"C:\Apps\busy.exe"], _extractor.Calls.Select(c => c.Path));
    }

    [Fact]
    public async Task Fifty_Requests_NeverRunMoreThanFourAtOnce() // AC-11
    {
        var service = Create();
        _extractor.Hold();
        var tasks = Enumerable.Range(0, 50).Select(i => service.GetAsync(Program($@"C:\Apps\app{i}.exe"), 36, Ct)).ToList();
        await WaitForAsync(() => _extractor.Started >= 4);
        await Task.Delay(50, Ct);
        _extractor.Release();
        await Task.WhenAll(tasks);

        Assert.Equal(50, _extractor.Calls.Count);
        Assert.InRange(_extractor.PeakConcurrency, 1, 4);
    }

    [Fact]
    public async Task Extraction_RunsOffTheCallingThread() // AC-12
    {
        var service = Create();
        var data = Program(@"C:\Apps\t.exe");
        var caller = 0;

        // A dedicated thread plays the UI thread (a pool thread could be reused by the extraction by chance).
        await Task.Factory.StartNew(
            () =>
            {
                caller = Environment.CurrentManagedThreadId;
                service.GetAsync(data, 36, Ct).GetAwaiter().GetResult();
            },
            Ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        Assert.NotEqual(caller, _extractor.Calls.Single().ThreadId);
    }

    [Fact]
    public async Task FailingExtraction_ReturnsNull_LogsDebug_AndIsCached() // AC-13
    {
        _extractor.Failure = new SystemIoException(IoErrorKind.Other, "x");
        var service = Create();
        var data = Program(@"C:\Apps\bad.exe");

        Assert.Null(await service.GetAsync(data, 36, Ct));
        Assert.Null(await service.GetAsync(data, 36, Ct));

        Assert.Single(_extractor.Calls);
        Assert.Single(_log.AtLevel(LogLevel.Debug));
    }

    [Fact]
    public async Task Cache_IsBounded_AndEvictsTheLeastRecentlyUsed() // AC-14
    {
        var service = Create(capacity: 3);
        var programs = Enumerable.Range(0, 4).Select(i => Program($@"C:\Apps\c{i}.exe")).ToList();
        for (var i = 0; i < 3; i++)
        {
            await service.GetAsync(programs[i], 36, Ct);
        }

        await service.GetAsync(programs[0], 36, Ct); // c0 is used again: c1 is now the oldest
        await service.GetAsync(programs[3], 36, Ct);

        Assert.Equal(3, service.CacheCount);
        Assert.Equal(2000, ProgramIconService.DefaultCapacity);
        var before = _extractor.Calls.Count;
        await service.GetAsync(programs[0], 36, Ct); // still cached
        Assert.Equal(before, _extractor.Calls.Count);
        await service.GetAsync(programs[1], 36, Ct); // evicted: extracted again
        Assert.Equal(before + 1, _extractor.Calls.Count);
    }

    [Fact]
    public async Task ChangedIcon_IsExtractedAgain_UnchangedIsNot() // AC-15
    {
        var service = Create();
        var a = Program(@"C:\Apps\a.exe");
        var b = Program(@"C:\Apps\b.exe");
        await service.GetAsync(a, 36, Ct);
        await service.GetAsync(b, 36, Ct);
        var c = Program(@"C:\Apps\b2.exe");
        var calls = _extractor.Calls.Count;

        await service.GetAsync(a, 36, Ct); // same key
        await service.GetAsync(c, 36, Ct); // another DisplayIcon

        Assert.Equal(calls + 1, _extractor.Calls.Count);
        Assert.Equal(@"C:\Apps\b2.exe", _extractor.Calls[^1].Path);
    }

    [Fact]
    public async Task OtherPixelSize_IsAnotherCacheEntry() // F-021 FR-6, DPI change
    {
        var service = Create();
        var data = Program(@"C:\Apps\d.exe");

        await service.GetAsync(data, 36, Ct);
        await service.GetAsync(data, 54, Ct);

        Assert.Equal([36, 54], _extractor.Calls.Select(c => c.PixelSize));
    }

    [Fact]
    public async Task ProgramWithoutSource_NeverReachesTheExtractor()
    {
        var service = Create();

        Assert.Null(await service.GetAsync(new ProgramData { DisplayIcon = new RegText("%UNKNOWN%\\x.exe", true) }, 36, Ct));

        Assert.Empty(_extractor.Calls);
    }

    [Fact]
    public void ExtractorContract_HasOnlyReadingMembers() // design: guard
    {
        var names = typeof(IIconExtractor).GetMethods().Select(m => m.Name);

        Assert.All(names, n => Assert.True(n.StartsWith("Extract", StringComparison.Ordinal) || n.StartsWith("Read", StringComparison.Ordinal), n));
    }
}
