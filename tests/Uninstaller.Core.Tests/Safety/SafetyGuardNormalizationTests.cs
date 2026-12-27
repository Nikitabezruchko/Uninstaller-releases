using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Safety;

namespace Uninstaller.Core.Tests.Safety;

/// <summary>F-008 S-19 (FR-8, FR-20): raw provider data through TargetRequest.</summary>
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

        var verdict = world.Evaluate(new TargetRequest.File(path, PathInputKind.Text, IsDirectory: true));

        VerdictAssert.Rejected(verdict, SafetyRuleId.S19, SafetyReason.NotNormalizable);
        Assert.Equal(expected, verdict.PathReason);
        Assert.Null(verdict.Target);
    }

    /// <summary>AC-9.</summary>
    [Theory]
    [InlineData(@"HKCR\Discord")]
    [InlineData(@"HKU\S-1-5-21-1\Software\X")]
    public void RegistryKey_UnsupportedHive_IsRejected(string key)
    {
        using var world = new GuardWorld();

        var verdict = world.Evaluate(new TargetRequest.RegistryKey(key, RegistryView.Registry64, PathInputKind.Text));

        VerdictAssert.Rejected(verdict, SafetyRuleId.S19, SafetyReason.NotNormalizable);
        Assert.Equal(PathRejectReason.UnsupportedForm, verdict.PathReason);
    }

    /// <summary>AC-10, FR-20.</summary>
    [Fact]
    public void EmptyIdentifiers_AreRejected_NamedServiceIsAllowed()
    {
        using var world = new GuardWorld();

        VerdictAssert.Rejected(world.Evaluate(new TargetRequest.Service("")), SafetyRuleId.S19, SafetyReason.EmptyIdentifier);
        VerdictAssert.Rejected(world.Evaluate(new TargetRequest.ScheduledTask("   ")), SafetyRuleId.S19, SafetyReason.EmptyIdentifier);
        VerdictAssert.Rejected(world.Evaluate(new TargetRequest.FirewallRule(" ")), SafetyRuleId.S19, SafetyReason.EmptyIdentifier);
        VerdictAssert.Allowed(world.Evaluate(new TargetRequest.Service("DiscordSvc")));
    }

    /// <summary>A request that normalizes is judged exactly like the target (FR-8): the allowed target carries the canonical path.</summary>
    [Fact]
    public void NormalizableRequest_IsEvaluatedAsTarget()
    {
        using var world = new GuardWorld();

        var allowed = world.Evaluate(new TargetRequest.File(@"%APPDATA%\Discord\", PathInputKind.Text, IsDirectory: true));
        var rejected = world.Evaluate(new TargetRequest.File(@"%windir%\System32", PathInputKind.Text, IsDirectory: true));

        VerdictAssert.Allowed(allowed);
        Assert.Equal(world.File(@"C:\Users\u\AppData\Roaming\Discord", isDirectory: true), allowed.Target);
        VerdictAssert.Rejected(rejected, SafetyRuleId.S03, SafetyReason.InsideProtectedFolder);
    }
}
