using System.Diagnostics;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Processes;

namespace Uninstaller.Platform.IntegrationTests.Processes;

/// <summary>BUG-047-01: only reading, only the test's own process (S-17) — nothing is closed.</summary>
public sealed class WindowsProcessManagerExitTests
{
    private static ProcessInstance Own()
    {
        using var self = Process.GetCurrentProcess();
        return new(self.Id, self.StartTime.ToUniversalTime().Ticks, self.SessionId, "sid", "path");
    }

    private static Task<bool> HasExitedAsync(ProcessInstance process) =>
        new WindowsProcessManager().HasExitedAsync(process, TimeSpan.Zero, TestContext.Current.CancellationToken);

    [Fact]
    public async Task ALiveProcess_HasNotExited() => Assert.False(await HasExitedAsync(Own()));

    [Fact]
    public async Task AnotherStartTime_TheIdWasReused_OurInstanceHasExited() =>
        Assert.True(await HasExitedAsync(Own() with { StartTimeUtcTicks = 1 }));

    [Fact]
    public async Task NoSuchProcess_HasExited() => Assert.True(await HasExitedAsync(Own() with { Pid = int.MaxValue - 3 }));
}
