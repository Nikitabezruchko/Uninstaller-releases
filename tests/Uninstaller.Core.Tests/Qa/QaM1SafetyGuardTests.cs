using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Tests.Safety;

namespace Uninstaller.Core.Tests.Qa;

/// <summary>M-1 QA: P-03 safety-2 T-1..T-3 and guard edge cases.</summary>
public sealed class QaM1SafetyGuardTests
{
    private const string Sfa = @"HKLM\SOFTWARE\Classes\SystemFileAssociations";

    [Theory]
    [InlineData(Sfa + @"\.mp4\shellex\{e357fccd-a995-4576-b01f-234630154e96}", RegistryView.Registry64)]
    [InlineData(Sfa + @"\image\shellex\ContextMenuHandlers", RegistryView.Registry32)]
    [InlineData(Sfa + @"\.mp4\shellex\{e357fccd-a995-4576-b01f-234630154e96}", RegistryView.Registry32)]
    public void T1_SfaCategoryHandlers_AreRejected(string key, RegistryView view)
    {
        using var world = new GuardWorld();
        var target = world.Key(key, view);

        VerdictAssert.Rejected(world.Evaluate(target), SafetyRuleId.S04);
        VerdictAssert.Rejected(world.Recheck(target), SafetyRuleId.S04);
    }

    [Fact]
    public void T2_SfaIn32BitView_Recheck_IsRejected()
    {
        using var world = new GuardWorld();
        var target = world.Key(Sfa + @"\.txt", RegistryView.Registry32);

        VerdictAssert.Rejected(world.Recheck(target), SafetyRuleId.S04, SafetyReason.ProtectedKey);
    }

    [Fact]
    public void T2_SfaValuesAndReset_Recheck()
    {
        using var world = new GuardWorld();

        VerdictAssert.Rejected(world.Recheck(world.Value(Sfa + @"\.txt", "")), SafetyRuleId.S04, SafetyReason.ProtectedKeyDefaultValue);
        VerdictAssert.Allowed(world.Recheck(world.Value(Sfa + @"\.txt\shell", "X")));
        VerdictAssert.Rejected(
            world.Recheck(new AssociationResetTarget(world.KeyPath(Sfa + @"\.txt"), "Discord.File")),
            SafetyRuleId.S04,
            SafetyReason.InvalidAssociationReset);
    }

    /// <summary>T-3: per F-008 FR-19 a reset is allowed only under Classes or Explorer\FileExts; OpenWith\FileExts is neither.</summary>
    [Fact]
    [Trait("Bug", "BUG-M1-02")]
    public void T3_AssociationReset_OnOpenWithFileExts_IsNotAllowedAndNothingMutated()
    {
        using var world = new GuardWorld();
        var reset = new AssociationResetTarget(world.KeyPath(@"HKCU\Software\Microsoft\Windows\Roaming\OpenWith\FileExts\.txt"), "Discord.File");

        var evaluate = world.Evaluate(reset);
        var recheck = world.Recheck(reset);

        VerdictAssert.Rejected(evaluate, SafetyRuleId.S04);
        VerdictAssert.Rejected(recheck, SafetyRuleId.S04);
    }
}
