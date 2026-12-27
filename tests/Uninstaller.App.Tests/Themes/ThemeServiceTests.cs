using NSubstitute;
using Uninstaller.App.Theming;
using Uninstaller.Core.Settings;

namespace Uninstaller.App.Tests.Themes;

/// <summary>F-015 AC-3, AC-4, AC-5: theme choice to surface, on fakes.</summary>
public sealed class ThemeServiceTests
{
    private static readonly AppSettings Base = new() { QuarantineFolder = @"C:\$UninstallerQuarantine" };
    private readonly ISettingsStore _store = Substitute.For<ISettingsStore>();
    private readonly FakeSystemTheme _system = new();
    private readonly RecordingSurface _surface = new();
    private readonly Queue<Action> _queue = new();

    private ThemeService Create() => new(_store, _system, _surface, action => { lock (_queue) { _queue.Enqueue(action); } });

    private void Drain()
    {
        while (true)
        {
            Action action;
            lock (_queue)
            {
                if (_queue.Count == 0)
                {
                    return;
                }

                action = _queue.Dequeue();
            }

            action();
        }
    }

    private void SettingsChanged(AppTheme from, AppTheme to) =>
        _store.Changed += NSubstitute.Raise.EventWith(_store, new SettingsChangedEventArgs(Base with { Theme = from }, Base with { Theme = to }));

    [Theory]
    [InlineData(AppTheme.Light, true, true)]
    [InlineData(AppTheme.Dark, true, false)]
    [InlineData(AppTheme.System, true, true)]
    [InlineData(AppTheme.System, false, false)]
    [InlineData(AppTheme.System, null, false)]
    public void Apply_PicksDictionaryForModeAndWindows_AC3(AppTheme mode, bool? windowsLight, bool expectedLight)
    {
        _system.Light = windowsLight;
        using var service = Create();

        service.Apply(mode);

        Assert.Equal(expectedLight, service.IsLight);
        Assert.Equal([expectedLight], _surface.Shown);
    }

    [Fact]
    public async Task SettingsChangedFromBackgroundThread_AppliedOnceViaPost_RepeatIgnored_AC4()
    {
        using var service = Create();
        service.Apply(AppTheme.Dark);
        _surface.Shown.Clear();

        await Task.Run(() => SettingsChanged(AppTheme.Dark, AppTheme.Light), TestContext.Current.CancellationToken);
        Assert.Empty(_surface.Shown);
        Drain();
        Assert.Equal([true], _surface.Shown);

        await Task.Run(() => SettingsChanged(AppTheme.Dark, AppTheme.Light), TestContext.Current.CancellationToken);
        Drain();
        Assert.Equal([true], _surface.Shown);
    }

    [Fact]
    public void SystemMode_FollowsWindows_OtherModesIgnoreIt_UnsubscribesOnLeave_AC5()
    {
        _system.Light = false;
        using var service = Create();
        service.Apply(AppTheme.System);
        Assert.Equal(1, _system.Subscribers);

        _system.Light = true;
        _system.Raise();
        Drain();
        Assert.True(service.IsLight);

        service.Apply(AppTheme.Dark);
        Assert.Equal(0, _system.Subscribers);
        _surface.Shown.Clear();
        _system.Light = true;
        _system.Raise();
        Drain();
        Assert.Empty(_surface.Shown);
        Assert.False(service.IsLight);
    }

    [Fact]
    public void Dispose_UnsubscribesEverything()
    {
        var service = Create();
        service.Apply(AppTheme.System);

        service.Dispose();

        Assert.Equal(0, _system.Subscribers);
    }

    private sealed class RecordingSurface : IThemeSurface
    {
        public List<bool> Shown { get; } = [];

        public void Show(bool light) => Shown.Add(light);
    }

    private sealed class FakeSystemTheme : ISystemTheme
    {
        private EventHandler? _changed;

        public bool? Light { get; set; }

        public int Subscribers => _changed?.GetInvocationList().Length ?? 0;

        public event EventHandler? Changed
        {
            add => _changed += value;
            remove => _changed -= value;
        }

        public bool? AppsUseLightTheme() => Light;

        public void Raise() => _changed?.Invoke(this, EventArgs.Empty);
    }
}
