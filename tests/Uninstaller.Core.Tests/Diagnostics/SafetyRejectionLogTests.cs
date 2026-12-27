using Microsoft.Extensions.Logging;
using Uninstaller.Core.Diagnostics;
using Uninstaller.Core.Safety;
using Uninstaller.Testing;

namespace Uninstaller.Core.Tests.Diagnostics;

/// <summary>F-086 FR-9, AC-9, AC-10: the schema of the "rejected by the guard" event and its way into the file.</summary>
public sealed class SafetyRejectionLogTests
{
    [Fact]
    public void SearchRejectionByS05_HasRuleStageTargetProviderProgramAndOwner_AC9()
    {
        var world = new LogWorld();
        var rejection = new SafetyRejection(
            SafetyRuleId.S05, SafetyStage.Search, @"D:\SteamLibrary\steamapps\common\Game\discord-rpc.dll", "files", "Discord", "Game");

        world.Provider.CreateLogger("Pipeline").LogRejection(rejection);
        world.Flush();

        var line = world.Lines("20261207")[1];
        Assert.Contains("[Information]", line, StringComparison.Ordinal);
        Assert.Contains("(1001 SafetyRejection)", line, StringComparison.Ordinal);
        foreach (var part in new[] { "S-05", "search", @"D:\SteamLibrary\steamapps\common\Game\discord-rpc.dll", "files", "Discord", "Game" })
        {
            Assert.Contains(part, line, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void RecheckRejectionByS13_HasRuleStageAndRegistryView_AC10()
    {
        var log = new ListLogger<SafetyRejectionLogTests>();

        log.LogRejection(new SafetyRejection(SafetyRuleId.S13, SafetyStage.Recheck, @"HKLM[32]\SOFTWARE\Vendor\App", null, "Discord", null));

        var entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Equal(SafetyRejectionLog.EventId, entry.EventId);
        Assert.Contains("S-13", entry.Message, StringComparison.Ordinal);
        Assert.Contains("recheck", entry.Message, StringComparison.Ordinal);
        Assert.Contains(@"HKLM[32]\SOFTWARE\Vendor\App", entry.Message, StringComparison.Ordinal);
    }
}
