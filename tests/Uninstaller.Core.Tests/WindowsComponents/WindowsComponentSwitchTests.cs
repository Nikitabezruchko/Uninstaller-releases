using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Tests.Launchers;
using Uninstaller.Core.WindowsComponents;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.WindowsComponents;

/// <summary>F-092 over fakes (S-17): dism.exe is never started.</summary>
public sealed class WindowsComponentSwitchTests
{
    private const string Dism = @"C:\Windows\System32\dism.exe";
    private readonly FakeSystem _system = FakeSystem.CreateDefault("alice");
    private readonly FakeProcessRunner _runner = new();
    private readonly MemoryJournal _journal = new();
    private readonly IWindowsFeatures _features = Substitute.For<IWindowsFeatures>();
    private readonly List<WindowsFeature> _state =
    [
        new("WindowsMediaPlayer", "Media Player", true), new("TelnetClient", " ", false), new("NetFx4-AdvSrvs", ".NET", true),
        new("SearchEngine-Client-Package", "Search", true), new("DirectPlay", "DirectPlay", null),
    ];

    public WindowsComponentSwitchTests()
    {
        if (!_system.FileSystem.Exists(@"C:\Windows\System32"))
        {
            _system.FileSystem.AddDirectory(@"C:\Windows\System32");
        }

        _system.FileSystem.AddFile(Dism);
        _features.GetFeaturesAsync(Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<WindowsFeature>)[.. _state]);
    }

    private WindowsComponentSwitch Switch() =>
        new(_features, _runner, _system.FileSystem, _system.Environment, _journal, new ListLogger<WindowsComponentSwitch>());

    [Fact]
    public async Task List_OnlyTheAllowedOnesWithAKnownState()
    {
        var list = await Switch().ListAsync(TestContext.Current.CancellationToken);

        Assert.Equal([("Media Player", true), ("TelnetClient", false)], list.Select(c => (c.Title, c.Enabled)));
    }

    [Theory]
    [InlineData("NetFx3")]
    [InlineData("MSRDC-Infrastructure")]
    [InlineData("NetFx4-AdvSrvs")]
    [InlineData("WCF-Services45")]
    [InlineData("Printing-Foundation-Features")]
    [InlineData("SearchEngine-Client-Package")]
    [InlineData("Windows-Defender-Default-Definitions")]
    public void Allowed_DoesNotNameWhatOthersNeed(string name) => Assert.DoesNotContain(name, WindowsComponentSwitch.Allowed);

    [Fact]
    public void Allowed_NamesArePlainArguments() =>
        Assert.All(WindowsComponentSwitch.Allowed, n => Assert.All(n, c => Assert.True(char.IsAsciiLetterOrDigit(c) || c == '-')));

    [Fact]
    public async Task TurnOff_RunsTheSystemDism_AndNeverRemovesTheFiles()
    {
        _runner.OnRun = (_, _) =>
        {
            _state[0] = _state[0] with { Enabled = false };
            return 0;
        };

        Assert.Equal(new(ComponentSwitchStatus.Done, 0), await Switch().SwitchAsync("WindowsMediaPlayer", enable: false));

        Assert.Equal([(Dism, "/English /Online /Disable-Feature /FeatureName:WindowsMediaPlayer /NoRestart /Quiet")], _runner.Calls);
    }

    /// <summary>Old and unsafe parts can only be turned off.</summary>
    [Theory]
    [InlineData("MicrosoftWindowsPowerShellV2")]
    [InlineData("SimpleTCP")]
    public async Task UnsafeOnes_AreNeverTurnedOn(string name)
    {
        _state.Add(new(name, name, false));

        Assert.DoesNotContain(await Switch().ListAsync(TestContext.Current.CancellationToken), c => c.Name == name);
        Assert.Equal(ComponentSwitchStatus.Refused, (await Switch().SwitchAsync(name, enable: true)).Status);
        Assert.Empty(_runner.Calls);

        _state[^1] = _state[^1] with { Enabled = true };
        _runner.OnRun = (_, _) =>
        {
            _state[^1] = _state[^1] with { Enabled = false };
            return 0;
        };
        Assert.Contains(await Switch().ListAsync(TestContext.Current.CancellationToken), c => c.Name == name);
        Assert.Equal(ComponentSwitchStatus.Done, (await Switch().SwitchAsync(name, enable: false)).Status);
    }

    [Theory]
    [InlineData(3010, ComponentSwitchStatus.DoneAfterReboot)]
    [InlineData(0, ComponentSwitchStatus.Failed)] // the state did not change
    [InlineData(5, ComponentSwitchStatus.Failed)]
    public async Task ExitCodeAndState_DecideTogether(int code, ComponentSwitchStatus expected)
    {
        _runner.OnRun = (_, _) => code;

        Assert.Equal(expected, (await Switch().SwitchAsync("WindowsMediaPlayer", enable: false)).Status);
    }

    [Theory]
    [InlineData("NetFx4-AdvSrvs", false)] // not of the list
    [InlineData("DirectPlay", true)] // unknown state
    [InlineData("WindowsMediaPlayer", true)] // already on
    [InlineData("x /Remove", false)]
    public async Task Refused_NothingIsStarted(string name, bool enable)
    {
        Assert.Equal(ComponentSwitchStatus.Refused, (await Switch().SwitchAsync(name, enable)).Status);
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public async Task JournalUnavailable_NothingIsStarted_S18()
    {
        _journal.Fails = true;

        Assert.Equal(ComponentSwitchStatus.JournalUnavailable, (await Switch().SwitchAsync("WindowsMediaPlayer", enable: false)).Status);
        Assert.Empty(_runner.Calls);
    }
}
