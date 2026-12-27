using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Safety;

namespace Uninstaller.Core.Tests.Safety;

/// <summary>F-008 S-03 FR-9: protected "self and ancestors"; their contents are allowed.</summary>
public sealed class SafetyGuardProtectedPathTests
{
    /// <summary>AC-11.</summary>
    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"D:\")]
    [InlineData(@"\\srv\share")]
    public void VolumeRoots_AreRejected(string path)
    {
        using var world = new GuardWorld();

        VerdictAssert.Rejected(world.Evaluate(world.File(path, isDirectory: true)), SafetyRuleId.S03, SafetyReason.VolumeRoot);
    }

    /// <summary>AC-12 (rejected part), AC-13, AC-15, plus the conservative rows of FR-9.</summary>
    [Theory]
    [InlineData(@"C:\Program Files")]
    [InlineData(@"C:\Program Files (x86)")]
    [InlineData(@"C:\Program Files\Common Files")]
    [InlineData(@"C:\Program Files (x86)\Common Files")]
    [InlineData(@"D:\Program Files")]
    [InlineData(@"E:\Program Files (x86)\Common Files")]
    [InlineData(@"C:\ProgramData")]
    [InlineData(@"D:\ProgramData")]
    [InlineData(@"C:\Users")]
    [InlineData(@"C:\Users\u")]
    [InlineData(@"C:\Users\Other")]
    [InlineData(@"C:\Users\Public")]
    [InlineData(@"D:\Users\Someone")]
    [InlineData(@"C:\Users\u\AppData")]
    [InlineData(@"C:\Users\u\AppData\Roaming")]
    [InlineData(@"C:\Users\u\AppData\Local")]
    [InlineData(@"C:\Users\u\AppData\LocalLow")]
    [InlineData(@"C:\Users\u\Documents")]
    [InlineData(@"C:\Users\u\Desktop")]
    [InlineData(@"C:\Users\u\Downloads")]
    [InlineData(@"C:\Users\u\AppData\Local\Temp")]
    [InlineData(@"C:\ProgramData\Microsoft\Windows\Start Menu\Programs")]
    [InlineData(@"C:\Users\u\AppData\Roaming\Microsoft\Windows\Start Menu\Programs")]
    [InlineData(@"C:\Users\u\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup")]
    [InlineData(@"C:\Users\u\AppData\Local\Programs")]
    [InlineData(@"C:\Users\u\AppData\Local\Packages")]
    [InlineData(@"C:\ProgramData\Package Cache")]
    [InlineData(@"C:\Users\u\AppData\Local\Microsoft\WindowsApps")]
    [InlineData(@"C:\Users\u\AppData\Roaming\Microsoft")]
    [InlineData(@"C:\Users\Public\Documents")]
    [InlineData(@"C:\Users\u\Saved Games")]
    [InlineData(@"C:\Users\u\Documents\My Games")]
    [InlineData(@"C:\Users\u\AppData\Roaming\Goldberg SteamEmu Saves")] // F-072
    [InlineData(@"C:\Users\u\AppData\Roaming\CODEX")]
    [InlineData(@"C:\ProgramData\Steam")]
    [InlineData(@"C:\ProgramData\Steam\CODEX")]
    [InlineData(@"C:\Users\Public\Documents\Steam\RLD!")]
    [InlineData(@"C:\Users\u\OneDrive")]
    [InlineData(@"C:\Users\u\AppData\Roaming\Microsoft\Windows\SendTo")]
    public void ProtectedFolders_AreRejected(string path)
    {
        using var world = new GuardWorld();
        var target = world.File(path, isDirectory: true);

        VerdictAssert.Rejected(world.Evaluate(target), SafetyRuleId.S03, SafetyReason.ProtectedFolder);
        VerdictAssert.Rejected(world.Recheck(target), SafetyRuleId.S03, SafetyReason.ProtectedFolder);
    }

    /// <summary>AC-12, AC-13, AC-15, AC-16: contents of "self and ancestors" locations are allowed.</summary>
    [Theory]
    [InlineData(@"C:\Program Files\Discord", true)]
    [InlineData(@"C:\Program Files\Common Files\Vendor", true)]
    [InlineData(@"C:\Users\u\AppData\Roaming\Discord", true)]
    [InlineData(@"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Discord Inc", true)]
    [InlineData(@"C:\Users\u\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Discord Inc", true)]
    [InlineData(@"C:\Users\u\AppData\Local\Programs\Discord", true)]
    [InlineData(@"C:\Users\u\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Discord Inc\Discord.lnk", false)]
    [InlineData(@"C:\Users\u\Desktop\Discord.lnk", false)]
    [InlineData(@"C:\Users\u\Documents\My Games\Fallout4", true)]
    [InlineData(@"C:\Users\u\Saved Games\Fallout 4", true)]
    [InlineData(@"C:\Users\u\AppData\Roaming\Goldberg SteamEmu Saves\1245620", true)] // F-072
    [InlineData(@"C:\ProgramData\Steam\CODEX\1245620", true)]
    public void ContentsOfProtectedFolders_AreAllowed(string path, bool isDirectory)
    {
        using var world = new GuardWorld();
        var target = world.File(path, isDirectory);

        VerdictAssert.Allowed(world.Evaluate(target));
        VerdictAssert.Allowed(world.Recheck(target));
    }

    /// <summary>P-20 (P-12 safety O-3): stores shared by many programs — the folder itself.</summary>
    [Theory]
    [InlineData(@"C:\Users\u\AppData\Local\Package Cache")]
    [InlineData(@"C:\ProgramData\regid.1991-06.com.microsoft")]
    [InlineData(@"C:\Users\u\AppData\Local\CrashDumps")]
    [InlineData(@"C:\Users\u\AppData\Local\VirtualStore")]
    [InlineData(@"C:\Users\u\AppData\Local\VirtualStore\Program Files")]
    [InlineData(@"C:\Users\u\AppData\Local\VirtualStore\Program Files (x86)")]
    [InlineData(@"C:\Users\u\AppData\Local\VirtualStore\Program Files (x86)\Common Files")]
    [InlineData(@"C:\Users\u\AppData\Local\VirtualStore\ProgramData")]
    [InlineData(@"C:\Users\u\AppData\Local\VirtualStore\Windows")]
    public void S03_SharedStores_AreRejected(string path)
    {
        using var world = new GuardWorld();

        VerdictAssert.Rejected(world.Evaluate(world.File(path, isDirectory: true)), SafetyRuleId.S03, SafetyReason.ProtectedFolder);
    }

    /// <summary>P-20: Package Cache, regid.* and the Windows mirror are protected with everything inside.</summary>
    [Theory]
    [InlineData(@"C:\ProgramData\Package Cache\{11111111-1111-1111-1111-111111111111}")]
    [InlineData(@"D:\ProgramData\Package Cache\x")]
    [InlineData(@"C:\Users\u\AppData\Local\Package Cache\x")]
    [InlineData(@"C:\ProgramData\RegID.1991-06.com.microsoft\a.swidtag")]
    [InlineData(@"C:\Users\u\AppData\Local\VirtualStore\Windows\win.ini")]
    public void S03_InsideSharedStores_IsRejected(string path)
    {
        using var world = new GuardWorld();

        VerdictAssert.Rejected(world.Evaluate(world.File(path)), SafetyRuleId.S03, SafetyReason.InsideProtectedFolder);
    }

    /// <summary>P-20: similar names and a program's own VirtualStore mirror stay removable.</summary>
    [Theory]
    [InlineData(@"C:\ProgramData\regidX")]
    [InlineData(@"C:\Users\u\AppData\Local\VirtualStore\Program Files (x86)\Zorbix")]
    [InlineData(@"C:\Users\u\AppData\Local\CrashDumps\zorbix.dmp")]
    public void S03_NextToSharedStores_IsAllowed(string path)
    {
        using var world = new GuardWorld();

        VerdictAssert.Allowed(world.Evaluate(world.File(path, isDirectory: true)));
    }

    /// <summary>AC-14: a moved known folder is protected at both locations; its contents are allowed.</summary>
    [Fact]
    public void MovedDocuments_ProtectedAtActualAndStandardLocation()
    {
        using var world = new GuardWorld();
        world.Files.AddDirectory(@"D:\Docs");
        world.Environment.AddVolume(@"D:\", VolumeKind.Fixed).SetKnownFolder(KnownFolder.Documents, @"D:\Docs");

        VerdictAssert.Rejected(world.Evaluate(world.File(@"D:\Docs", isDirectory: true)), SafetyRuleId.S03, SafetyReason.ProtectedFolder);
        VerdictAssert.Rejected(world.Evaluate(world.File(@"C:\Users\u\Documents", isDirectory: true)), SafetyRuleId.S03, SafetyReason.ProtectedFolder);
        VerdictAssert.Allowed(world.Evaluate(world.File(@"D:\Docs\Discord", isDirectory: true)));
        VerdictAssert.Rejected(world.Evaluate(world.File(@"D:\Docs\My Games", isDirectory: true)), SafetyRuleId.S03, SafetyReason.ProtectedFolder); // F-071
        VerdictAssert.Allowed(world.Evaluate(world.File(@"D:\Docs\My Games\Fallout4", isDirectory: true)));
    }

    /// <summary>ADR-010 / F-007: a protected folder written differently is the same folder.</summary>
    [Fact]
    public void ProtectedFolder_WrittenDifferently_IsStillProtected()
    {
        using var world = new GuardWorld();
        world.Files.AddShortName(@"C:\Program Files (x86)", "PROGRA~2");

        var shortName = world.Evaluate(new TargetRequest.File(@"C:\PROGRA~2\", PathInputKind.Text, IsDirectory: true));
        var dotDot = world.Evaluate(new TargetRequest.File(@"C:\Users\u\..\..\Windows", PathInputKind.Text, IsDirectory: true));

        VerdictAssert.Rejected(shortName, SafetyRuleId.S03, SafetyReason.ProtectedFolder);
        VerdictAssert.Rejected(dotDot, SafetyRuleId.S03, SafetyReason.ProtectedFolder);
    }
}
