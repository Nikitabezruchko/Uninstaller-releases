using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Safety;

namespace Uninstaller.Core.Tests.Safety;

public sealed class VolumePolicyTests
{
    [Fact]
    public void SecondLetter_RejectsBoth_OnlyEvaluateUsesCache()
    {
        using var world = new GuardWorld();
        var target = world.File(@"C:\Games\App\x");
        VerdictAssert.Allowed(world.Evaluate(target));
        world.Environment.AddVolumeLetter(@"C:\", @"X:\");
        VerdictAssert.Allowed(world.Evaluate(target));
        VerdictAssert.Rejected(world.Recheck(target), SafetyRuleId.S12, SafetyReason.UnsupportedVolume);
        VerdictAssert.Rejected(world.Evaluate(world.File(@"X:\Games\App\x")), SafetyRuleId.S12, SafetyReason.UnsupportedVolume);
    }

    [Theory]
    [InlineData(VolumeKind.Network, "NTFS", false)]
    [InlineData(VolumeKind.Removable, "NTFS", false)]
    [InlineData(VolumeKind.Fixed, "exFAT", false)]
    [InlineData(VolumeKind.Fixed, "ReFS", true)]
    public void Unsupported_RejectsSearchAndRecheck(VolumeKind kind, string format, bool readOnly)
    {
        using var world = new GuardWorld();
        world.Environment.AddVolume(@"Z:\", kind, format, isReadOnly: readOnly);
        var target = world.File(@"Z:\Games\App\x");
        VerdictAssert.Rejected(world.Evaluate(target), SafetyRuleId.S12, SafetyReason.UnsupportedVolume);
        VerdictAssert.Rejected(world.Recheck(target), SafetyRuleId.S12, SafetyReason.UnsupportedVolume);
    }
}
