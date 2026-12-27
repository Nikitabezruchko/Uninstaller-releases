using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Uninstaller.App.Screens.Quarantine;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Refresh;
using Uninstaller.Core.Settings;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.App.Tests.Screens.Quarantine;

/// <summary>F-043 FR-8: before a refused restore is repeated the list of programs is read again and the answer waits for all of it (S-05).</summary>
public sealed class CatalogReloadTests : IDisposable
{
    private readonly FakeProgramSource _registry = new("registry");
    private readonly FakeProgramSource _store = new("store");
    private readonly ProgramCatalog _catalog;
    private readonly CatalogRefreshCoordinator _coordinator;
    private readonly CatalogReload _reload;
    private readonly FakeSystemChangeMonitor _monitor = new();
    private readonly FakeTimeProvider _time = TestClock.Create();

    public CatalogReloadTests()
    {
        var system = FakeSystem.CreateDefault("u");
        var settings = Substitute.For<ISettingsStore>();
        settings.Current.Returns(new AppSettings { QuarantineFolder = @"C:\Q" });
        var checker = new InstallPathChecker(new PathNormalizer(system.Environment, system.FileSystem), system.Environment, system.FileSystem,
            new ListLogger<InstallPathChecker>());
        _catalog = new ProgramCatalog([_registry, _store], [], [], checker, _time, new ListLogger<ProgramCatalog>());
        _coordinator = new CatalogRefreshCoordinator(_catalog, _monitor, settings, _time, new ListLogger<CatalogRefreshCoordinator>());
        _reload = new CatalogReload(_catalog, _coordinator);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _coordinator.Dispose();

    [Fact]
    public async Task ALoadedList_IsNotReadAgain()
    {
        await _catalog.LoadAsync(Ct);

        Assert.True(await _reload.EnsureLoadedAsync(Ct));

        Assert.Equal((1, 1), (_registry.ReadCount, _store.ReadCount));
    }

    [Fact]
    public async Task ASourceThatFailedBefore_IsReadAgain_AndTheAnswerWaitsForAllOfThem()
    {
        _store.Failure = new InvalidOperationException("the store does not answer");
        await _catalog.LoadAsync(Ct);
        _store.Failure = null;
        _store.Hold();

        var answer = _reload.EnsureLoadedAsync(Ct);
        await Task.Delay(50, Ct);
        Assert.False(answer.IsCompleted);
        _store.Release();

        Assert.True(await answer.WaitAsync(TimeSpan.FromSeconds(8), Ct));
        Assert.Equal(SourceState.Loaded, _catalog.Current.Sources["store"].State);
    }

    [Fact]
    public async Task ASourceThatFailsAgain_IsAnswered_NotWaitedForever()
    {
        _store.Failure = new InvalidOperationException("the store does not answer");

        Assert.False(await _reload.EnsureLoadedAsync(Ct).WaitAsync(TimeSpan.FromSeconds(8), Ct));
    }

    /// <summary>A change noticed in the background reads one source: its end is not the answer, and nothing else would ever come.</summary>
    [Fact]
    public async Task WhileOneSourceIsReadInTheBackground_TheAnswerIsThatOfTheFullRead()
    {
        _store.Failure = new InvalidOperationException("the store does not answer");
        _coordinator.Start();
        await UntilAsync(() => _monitor.ActiveCount == 5 && _catalog.Current.Sources.GetValueOrDefault("store")?.State == SourceState.Failed && !_coordinator.IsRefreshing);
        _registry.Hold();
        _monitor.Raise(WatchTarget.UninstallMachine64);
        _time.Advance(TimeSpan.FromSeconds(1.5));
        await UntilAsync(() => _registry.ReadCount == 2);

        _store.Failure = null;
        var answer = _reload.EnsureLoadedAsync(Ct);
        _registry.Release();

        Assert.True(await answer.WaitAsync(TimeSpan.FromSeconds(8), Ct));
        Assert.Equal(2, _store.ReadCount);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), "Timed out waiting for the condition.");
            await Task.Delay(5, Ct);
        }
    }

    [Fact]
    public async Task Cancelled_DoesNotWaitForTheSources()
    {
        _store.Hold();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var answer = _reload.EnsureLoadedAsync(cancel.Token);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => answer);
        _store.Release();
    }
}
