using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Refresh;
using Uninstaller.Core.Settings;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Programs.Refresh;

/// <summary>F-026 AC-1…AC-3, AC-6, AC-8…AC-14, AC-17; ADR-013. Fake monitor, fake time, real catalog on fake sources (S-17).</summary>
public sealed class CatalogRefreshCoordinatorTests : IDisposable
{
    private readonly FakeTimeProvider _time = TestClock.Create();
    private readonly FakeProgramSource _registry = new("registry");
    private readonly FakeProgramSource _store = new("store");
    private readonly FakeSystemChangeMonitor _monitor = new();
    private readonly ISettingsStore _settings = Substitute.For<ISettingsStore>();
    private readonly ListLogger<CatalogRefreshCoordinator> _log = new();
    private readonly ProgramCatalog _catalog;
    private readonly CatalogRefreshCoordinator _coordinator;
    private readonly BlockingEnricher _blocker = new();

    public CatalogRefreshCoordinatorTests() : this(autoRefresh: true)
    {
    }

    /// <summary>Timers that fire a little EARLY, like a real timer with a coarse clock (R1-1).</summary>
    private sealed class EarlyTimeProvider(FakeTimeProvider inner, TimeSpan early) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            new EarlyTimer(inner.CreateTimer(callback, state, Shorten(dueTime), period));

        private TimeSpan Shorten(TimeSpan due) => due > early ? due - early : TimeSpan.Zero;

        private sealed class EarlyTimer(ITimer timer) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => timer.Change(dueTime, period); // only the first arming is early

            public void Dispose() => timer.Dispose();

            public ValueTask DisposeAsync() => timer.DisposeAsync();
        }
    }

    private CatalogRefreshCoordinatorTests(bool autoRefresh)
    {
        _settings.Current.Returns(Settings(autoRefresh));
        var system = FakeSystem.CreateDefault("u");
        var checker = new InstallPathChecker(new PathNormalizer(system.Environment, system.FileSystem), system.Environment, system.FileSystem, new ListLogger<InstallPathChecker>());
        _registry.Records = [CatalogRig.Rec("reg:A", new ProgramData { DisplayName = "A" })];
        _store.Records = [CatalogRig.Rec("store:S", new ProgramData { DisplayName = "S" }, source: "store")];
        _catalog = new ProgramCatalog([_registry, _store], [_blocker], [new BuiltInProgramClassifier()], checker, _time, new ListLogger<ProgramCatalog>());
        _coordinator = new CatalogRefreshCoordinator(_catalog, _monitor, _settings, _time, _log);
    }

    public void Dispose() => _coordinator.Dispose();

    private static AppSettings Settings(bool autoRefresh) => new() { QuarantineFolder = @"C:\Q", AutoRefresh = autoRefresh };

    private void SetAutoRefresh(bool value)
    {
        var previous = _settings.Current;
        var next = Settings(value);
        _settings.Current.Returns(next);
        _settings.Changed += Raise.Event<EventHandler<SettingsChangedEventArgs>>(_settings, new SettingsChangedEventArgs(previous, next));
    }

    private static Task WaitAsync(Func<bool> condition) => CatalogRig.WaitForAsync(condition);

    /// <summary>Starts and waits until the first load is completely over (no run active).</summary>
    private async Task StartedAsync()
    {
        _coordinator.Start();
        await WaitAsync(() => _registry.ReadCount == 1 && _store.ReadCount == 1 && !_coordinator.IsRunning && _monitor.SubscribeCalls >= (_settings.Current.AutoRefresh ? 5 : 0)); // subscribing runs in the pool
    }

    private async Task AdvanceAsync(TimeSpan span, int expectedRegistry, int expectedStore)
    {
        _time.Advance(span);
        await WaitAsync(() => _registry.ReadCount == expectedRegistry && _store.ReadCount == expectedStore && !_coordinator.IsRunning);
    }

    [Fact]
    public async Task Signal_RereadsOnlyTheRegistrySource_After1500ms_AC1()
    {
        await StartedAsync();

        _monitor.Raise(WatchTarget.UninstallMachine64);
        _time.Advance(TimeSpan.FromMilliseconds(1400));
        Assert.Equal(1, _registry.ReadCount);
        await AdvanceAsync(TimeSpan.FromMilliseconds(100), expectedRegistry: 2, expectedStore: 1);
    }

    [Fact]
    public async Task TimerFiringBeforeTheDeadline_StillEndsInTheRead_R1_1()
    {
        using var early = new CatalogRefreshCoordinator(_catalog, _monitor, _settings, new EarlyTimeProvider(_time, TimeSpan.FromMilliseconds(10)), _log);
        early.Start();
        await WaitAsync(() => _registry.ReadCount == 1 && _store.ReadCount == 1 && !early.IsRunning && _monitor.ActiveCount == 5);

        _monitor.Raise(WatchTarget.UninstallMachine64);
        _time.Advance(TimeSpan.FromMilliseconds(1495)); // the timer fires 5 ms before the 1.5 s deadline: it must re-arm for the rest
        Assert.Equal(1, _registry.ReadCount);
        _time.Advance(TimeSpan.FromMilliseconds(10));

        await WaitAsync(() => _registry.ReadCount == 2);
    }

    [Fact]
    public async Task StoreSignal_RereadsOnlyStore_AC6()
    {
        await StartedAsync();

        _monitor.Raise(WatchTarget.StorePackages);

        await AdvanceAsync(TimeSpan.FromMilliseconds(1500), expectedRegistry: 1, expectedStore: 2);
    }

    [Fact]
    public async Task TenSignalsInABurst_GiveOneRead_AC2()
    {
        await StartedAsync();

        for (var i = 0; i < 10; i++)
        {
            _monitor.Raise(WatchTarget.UninstallUser64);
            _time.Advance(TimeSpan.FromMilliseconds(100));
        }

        Assert.Equal(1, _registry.ReadCount); // 1.5 s after the LAST signal, not before
        await AdvanceAsync(TimeSpan.FromMilliseconds(1500), expectedRegistry: 2, expectedStore: 1);
    }

    [Fact]
    public async Task ContinuousSignals_StillReadAtLeastEveryFiveSeconds_AC3()
    {
        await StartedAsync();

        for (var i = 0; i < 24; i++) // 12 s, a signal every 500 ms
        {
            _monitor.Raise(WatchTarget.UninstallMachine64);
            _time.Advance(TimeSpan.FromMilliseconds(500));
            await WaitAsync(() => !_coordinator.IsRunning);
        }

        _time.Advance(TimeSpan.FromSeconds(2));
        await WaitAsync(() => !_coordinator.IsRunning);
        var reads = _registry.ReadCount - 1;
        Assert.InRange(reads, 2, 8);
    }

    [Fact]
    public async Task SettingOff_ReleasesTheSubscriptions_AndLaterSignalsDoNothing_AC8()
    {
        await StartedAsync();
        Assert.Equal(5, _monitor.ActiveCount);

        SetAutoRefresh(false);

        Assert.Equal(0, _monitor.ActiveCount); // released synchronously
        _monitor.Raise(WatchTarget.UninstallMachine64, includeDisposed: true); // a signal that raced the release
        _time.Advance(TimeSpan.FromSeconds(10));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(1, _registry.ReadCount);
    }

    [Fact]
    public async Task SettingOn_SubscribesAndReadsEverything_AC9()
    {
        SetOffAtStart();
        await StartedAsync();
        Assert.Equal(0, _monitor.SubscribeCalls);

        SetAutoRefresh(true);

        Assert.Equal(5, _monitor.ActiveCount);
        await WaitAsync(() => _registry.ReadCount == 2 && _store.ReadCount == 2 && !_coordinator.IsRunning);
    }

    private void SetOffAtStart() => _settings.Current.Returns(Settings(false));

    [Fact]
    public async Task SettingToggledManyTimes_LastValueWins_NoSecondMonitor_AC9()
    {
        await StartedAsync();

        SetAutoRefresh(false);
        SetAutoRefresh(true);
        SetAutoRefresh(false);
        SetAutoRefresh(true);

        Assert.Equal(5, _monitor.ActiveCount);
        await WaitAsync(() => !_coordinator.IsRunning);
    }

    [Fact]
    public async Task F5_WorksWhenAutoRefreshIsOff_AndASecondOneDuringSourceReadingIsIgnored_AC10()
    {
        SetOffAtStart();
        await StartedAsync();
        _registry.Hold();

        Assert.True(_coordinator.RefreshAll());
        await WaitAsync(() => _registry.ReadCount == 2);
        Assert.True(_coordinator.IsRefreshing);
        Assert.False(_coordinator.RefreshAll()); // the sources are being read

        _registry.Release();
        await WaitAsync(() => _store.ReadCount == 2 && !_coordinator.IsRunning);
        Assert.Equal(2, _registry.ReadCount);
        Assert.False(_coordinator.IsRefreshing);
    }

    /// <summary>FR-8: only a repeated F5 is ignored. A change noticed in the background reads one source, which is not what the key asks for.</summary>
    [Fact]
    public async Task F5_WhileOneSourceIsReadInTheBackground_IsDoneRightAfterIt()
    {
        await StartedAsync();
        _registry.Hold();
        _monitor.Raise(WatchTarget.UninstallMachine64);
        _time.Advance(TimeSpan.FromMilliseconds(1500));
        await WaitAsync(() => _registry.ReadCount == 2);
        Assert.False(_coordinator.IsRefreshing);

        Assert.True(_coordinator.RefreshAll());
        Assert.True(_coordinator.IsRefreshing); // at once: the user sees that the key was heard
        Assert.False(_coordinator.RefreshAll());

        _registry.Release();
        await WaitAsync(() => _store.ReadCount == 2 && !_coordinator.IsRunning);
        Assert.Equal(3, _registry.ReadCount);
        Assert.False(_coordinator.IsRefreshing);
    }

    [Fact]
    public async Task RequestDuringEnrichment_CancelsTheRun_AndTheNextOneCoversBothSources_ADR013()
    {
        _blocker.Enabled = true;
        _coordinator.Start();
        await WaitAsync(() => _blocker.Runs == 1 && _monitor.ActiveCount == 5); // the first (full) run sits in the enricher: its sources are read

        _monitor.Raise(WatchTarget.UninstallMachine64);
        _time.Advance(TimeSpan.FromMilliseconds(1500)); // asks for {registry}; the full run is cancelled and its sources return

        await WaitAsync(() => _blocker.Runs >= 2 && _registry.ReadCount == 2 && _store.ReadCount == 2); // the union of null (all) and {registry}
    }

    [Fact]
    public async Task SubscriptionFailure_IsLogged_RetriedAfterFiveSeconds_ThreeTimesAtMost_AndF5StillWorks_AC11()
    {
        _monitor.FailWith = t => t == WatchTarget.StorePackages ? new SystemIoException(IoErrorKind.Other, "store") : null;
        await StartedAsync();
        Assert.Equal(5, _monitor.SubscribeCalls); // 5 targets, one of them failed
        Assert.Contains(_log.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning);

        for (var i = 0; i < 3; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(5));
            await WaitAsync(() => _monitor.SubscribeCalls == 6 + i && !_coordinator.IsRunning);
        }

        _time.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(8, _monitor.SubscribeCalls); // no fourth retry
        Assert.True(_coordinator.RefreshAll());
        await WaitAsync(() => _registry.ReadCount >= 2);
    }

    [Fact]
    public async Task SignalBeforeTheFirstLoadEnds_IsNotLost_AC13()
    {
        _registry.Hold();
        _coordinator.Start();
        await WaitAsync(() => _registry.ReadCount == 1 && _monitor.ActiveCount == 5); // subscribing runs in the pool

        _monitor.Raise(WatchTarget.UninstallUser64);
        _time.Advance(TimeSpan.FromMilliseconds(1500));
        Assert.Equal(1, _registry.ReadCount); // the first load is still reading its sources: the request only waits
        _registry.Release();

        await WaitAsync(() => _registry.ReadCount == 2 && !_coordinator.IsRunning);
    }

    [Fact]
    public async Task FailedReread_KeepsThePreviousProgramsAndMarksTheSource_AC12()
    {
        await StartedAsync();
        _registry.Failure = new InvalidOperationException("boom");

        _monitor.Raise(WatchTarget.UninstallMachine64);
        await AdvanceAsync(TimeSpan.FromMilliseconds(1500), expectedRegistry: 2, expectedStore: 1);

        Assert.Equal(SourceState.Failed, _catalog.Current.Sources["registry"].State);
        Assert.NotNull(_catalog.Current.Find(new ProgramId("reg:A")));
    }

    [Fact]
    public async Task ActiveRemovalScenario_DoesNotChangeTheBehaviour_AC14()
    {
        // The coordinator has no notion of a running scenario: a signal is handled like any other (ADR-006 p.5).
        await StartedAsync();
        _registry.Records = [];

        _monitor.Raise(WatchTarget.UninstallMachine32);
        await AdvanceAsync(TimeSpan.FromMilliseconds(1500), expectedRegistry: 2, expectedStore: 1);

        Assert.Null(_catalog.Current.Find(new ProgramId("reg:A")));
    }

    [Fact]
    public async Task Dispose_ReleasesTheSubscriptions_AndStopsTheTimers()
    {
        await StartedAsync();
        _monitor.Raise(WatchTarget.UninstallMachine64);

        _coordinator.Dispose();
        _time.Advance(TimeSpan.FromSeconds(10));
        await Task.Delay(50, TestContext.Current.CancellationToken);

        Assert.Equal(0, _monitor.ActiveCount);
        Assert.Equal(1, _registry.ReadCount);
        Assert.False(_coordinator.RefreshAll());
    }

    private sealed class BlockingEnricher : IProgramEnricher
    {
        private int _runs;

        public string Id => "block";

        public volatile bool Enabled;

        public int Runs => Volatile.Read(ref _runs);

        public async Task EnrichAsync(CatalogSnapshot current, IPatchSink sink, CancellationToken ct)
        {
            if (!Enabled)
            {
                return;
            }

            Interlocked.Increment(ref _runs);
            await Task.Delay(Timeout.Infinite, ct); // returns only by the cancellation of a newer request
        }
    }
}
