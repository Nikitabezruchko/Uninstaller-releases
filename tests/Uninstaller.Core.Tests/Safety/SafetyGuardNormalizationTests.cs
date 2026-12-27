using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Safety;

namespace Uninstaller.Core.Tests.Safety;

/// <summary>F-008 S-19 (FR-8, FR-20): raw paths through EvaluatePath. Raw registry keys and identifiers: see PathNormalizerRejectionTests and FindingTargetTests, no target can be made of them.</summary>
public sealed class SafetyGuardNormalizationTests
{
    /// <summary>AC-8.</summary>
    [Theory]
    [InlineData("", PathRejectReason.Empty)]
    [InlineData(@"%UNKNOWN%\x", PathRejectReason.UnexpandedVariable)]
    [InlineData(@"\", PathRejectReason.Empty)]
    [InlineData(@"App\x", PathRejectReason.Relative)]
    public void FilePath_NotNormalizable_IsRejected(string path, PathRejectReason expected)
    {
        using var world = new GuardWorld();

        var verdict = world.EvaluatePath(path, isDirectory: true);

        VerdictAssert.Rejected(verdict, SafetyRuleId.S19, SafetyReason.NotNormalizable);
        Assert.Equal(expected, verdict.PathReason);
        Assert.Null(verdict.Target);
    }

    /// <summary>A path that normalizes is judged exactly like the target (FR-8): the allowed target carries the canonical path.</summary>
    [Fact]
    public void NormalizablePath_IsEvaluatedAsTarget()
    {
        using var world = new GuardWorld();

        var allowed = world.EvaluatePath(@"%APPDATA%\Discord\", isDirectory: true);
        var rejected = world.EvaluatePath(@"%windir%\System32", isDirectory: true);

        VerdictAssert.Allowed(allowed);
        Assert.Equal(world.File(@"C:\Users\u\AppData\Roaming\Discord", isDirectory: true), allowed.Target);
        VerdictAssert.Rejected(rejected, SafetyRuleId.S03, SafetyReason.InsideProtectedFolder);
    }
}
