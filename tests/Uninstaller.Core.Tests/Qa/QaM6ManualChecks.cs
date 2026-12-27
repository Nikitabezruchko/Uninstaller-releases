namespace Uninstaller.Core.Tests.Qa;

/// <summary>M-6 QA: safety T-N items that need Sandbox / a VM / an interactive admin session. Listed as skipped so they stay visible (S-17).</summary>
public sealed class QaM6ManualChecks
{
    [Fact(Skip = "Manual (Sandbox, admin): P-60 T-1 RealStart_ChildIsNotElevated by SID S-1-16-*, then AC-17: steam.exe is not elevated in Task Manager.")]
    public void P60_T1_RealChildIsMediumIntegrity() { }

    [Fact(Skip = "Manual (Sandbox): P-60 T-2 UAC off (EnableLUA=0) and built-in Administrator: launcher game removal gives 'needs unelevated start', launcher not started.")]
    public void P60_T2_UacOffAndBuiltInAdministrator_FailsClosed() { }

    [Fact(Skip = "Manual: P-60 T-3 over-the-shoulder elevation (another admin's credentials): 'needs unelevated start', nothing started.")]
    public void P60_T3_OverTheShoulderElevation_FailsClosed() { }

    [Fact(Skip = "Manual (Sandbox): P-49..P-54 T-1/T-2 record real registry/manifest values of Steam, Epic, GOG, Ubisoft, EA, Riot, Battle.net and compare with the templates.")]
    public void P49_P54_RealLauncherFormats() { }

    [Fact(Skip = "Manual (Sandbox): AC-17 of F-069 per launcher: remove a game through the real launcher (Steam, Epic, Ubisoft, Riot, Battle.net) and see 'Removed' after the record disappears.")]
    public void F069_AC17_PerLauncherRealRemoval() { }

    [Fact(Skip = "Manual (Sandbox): P-59 T-6 real EAC / EAC_EOS / BattlEye names, marker depth in Unreal games, FR-3 timing on hundreds of programs.")]
    public void P59_T6_RealAntiCheatLayouts() { }

    [Fact(Skip = "Manual (UI): P-57 T-6 / P-58 T-7 Saves group: warning visible, nothing ticked (Medium too), group ticked only by click; emulator reason text ru/en.")]
    public void P57_P58_SavesGroupUi() { }

    [Fact(Skip = "Manual: P-49 T-10 one uninstall session at a time (launcher game vs F-044 in parallel); needs the UI workflow.")]
    public void P49_T10_SingleSession() { }
}
