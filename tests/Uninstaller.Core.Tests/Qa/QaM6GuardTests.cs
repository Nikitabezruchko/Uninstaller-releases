using Uninstaller.Core.Tests.Safety;

namespace Uninstaller.Core.Tests.Qa;

/// <summary>M-6 QA: safety T-N of P-57 (T-2) and P-58 (T-4): the S-14 re-check right before deleting rejects shared roots. Fakes only (S-17).</summary>
public sealed class QaM6GuardTests
{
    [Theory]
    [InlineData(@"C:\Users\u\Documents\My Games")]
    [InlineData(@"C:\Users\u\Saved Games")]
    [InlineData(@"C:\Users\u\Documents")]
    [InlineData(@"C:\Users\u\AppData\LocalLow")]
    public void P57_T2_SaveLocationRoots_AreRejectedOnRecheck(string path)
    {
        using var world = new GuardWorld();
        world.Files.AddDirectory(path);

        var verdict = world.Recheck(world.File(path, isDirectory: true));

        Assert.False(verdict.IsAllowed, $"{path} must not be deletable as a whole");
    }

    [Theory]
    [InlineData(@"C:\ProgramData\Steam")]
    [InlineData(@"C:\ProgramData\Steam\CODEX")]
    [InlineData(@"C:\Users\u\AppData\Roaming\Goldberg SteamEmu Saves")]
    [InlineData(@"C:\Users\u\AppData\Roaming\CODEX")]
    public void P58_T4_EmulatorRootsOfSteamEmu_AreRejectedOnRecheck(string path)
    {
        using var world = new GuardWorld();
        world.Files.AddDirectory(path);

        var verdict = world.Recheck(world.File(path, isDirectory: true));

        Assert.False(verdict.IsAllowed, $"{path} must not be deletable as a whole");
    }

    [Theory]
    [InlineData(@"C:\Users\u\Documents\My Games\ZorbixQuest")]
    [InlineData(@"C:\Users\u\Saved Games\Zorbix Quest")]
    [InlineData(@"C:\ProgramData\Steam\CODEX\480")]
    public void ControlGroup_ChildOfTheRoot_IsNotRejectedBySafetyGuardAlone(string path)
    {
        using var world = new GuardWorld();
        world.Files.AddDirectory(path);

        var verdict = world.Recheck(world.File(path, isDirectory: true));

        Assert.True(verdict.IsAllowed);
    }
}
