using Microsoft.Extensions.DependencyInjection;
using Uninstaller.App.Startup;
using Uninstaller.Core.Abstractions;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.App.Tests.Startup;

/// <summary>F-086 AC-19: a second instance builds nothing — no container, so no window, settings, journal or quarantine.</summary>
public sealed class StartupCoordinatorTests
{
    private sealed class Messages : IStartupMessages
    {
        public int Blocked { get; private set; }

        public int Failures { get; private set; }

        public void ShowLaunchBlocked() => Blocked++;

        public void ShowStartupFailure(string logsPath) => Failures++;

        public int NotSent { get; private set; }

        public void ShowRequestNotSent() => NotSent++;
    }

    [Theory]
    [InlineData(SingleInstanceState.ActivatedExisting, 0)]
    [InlineData(SingleInstanceState.RunningInOtherSession, 1)]
    public void SecondInstance_DoesNotBuildAnything_AndReturnsNull(SingleInstanceState state, int expectedMessages)
    {
        var messages = new Messages();
        var built = 0;

        var result = new StartupCoordinator(new FakeSingleInstance(state), messages).Start(() =>
        {
            built++;
            return new ServiceCollection().BuildServiceProvider();
        });

        Assert.Null(result);
        Assert.Equal(0, built);
        Assert.Equal(expectedMessages, messages.Blocked);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public void SecondInstance_PassesThePath_AndTellsWhenItCannot(bool delivered, int messagesShown)
    {
        var messages = new Messages();
        var instance = new FakeSingleInstance(SingleInstanceState.ActivatedExisting) { SendSucceeds = delivered };
        var path = StartupCoordinator.OpenPath(["--uninstall", @"C:\a.exe"]);

        new StartupCoordinator(instance, messages).Start(() => throw new InvalidOperationException("not built"), path);

        Assert.Equal([@"C:\a.exe"], instance.Sent);
        Assert.Equal(messagesShown, messages.NotSent);
        Assert.Null(StartupCoordinator.OpenPath(["--uninstall"]));
    }

    [Fact]
    public void FirstInstance_BuildsTheContainer_WithoutMessages()
    {
        var messages = new Messages();
        var instance = new FakeSingleInstance(SingleInstanceState.First);

        using var services = new StartupCoordinator(instance, messages).Start(() => new ServiceCollection().BuildServiceProvider());

        Assert.NotNull(services);
        Assert.Equal(1, instance.AcquireCalls);
        Assert.Equal(0, messages.Blocked);
    }
}
