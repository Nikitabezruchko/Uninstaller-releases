using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Settings;

namespace Uninstaller.Core.Tests.Safety;

/// <summary>F-008 S-03 FR-10 – FR-13: whole-protected trees, quarantine folders, the marker, drive aliases.</summary>
public sealed class SafetyGuardProtectedTreeTests
{
    /// <summary>AC-17, AC-18.</summary>
    [Theory]
    [InlineData(@"C:\Windows", true, SafetyReason.ProtectedFolder)]
    [InlineData(@"C:\WINDOWS\System32\drivers\x.sys", false, SafetyReason.InsideProtectedFolder)]
    [InlineData(@"D:\Windows\x", false, SafetyReason.InsideProtectedFolder)]
    [InlineData(@"C:\Windows.old\x", false, SafetyReason.InsideProtectedFolder)]
    [InlineData(@"C:\Program Files\WindowsApps\Pkg_1.0_x64__abc\x.dll", false, SafetyReason.InsideProtectedFolder)]
    [InlineData(@"D:\WindowsApps\Pkg\x", false, SafetyReason.InsideProtectedFolder)]
    [InlineData(@"C:\System Volume Information\x", false, SafetyReason.InsideProtectedFolder)]
    [InlineData(@"D:\$Recycle.Bin\S-1-5-21\x", false, SafetyReason.InsideProtectedFolder)]
    [InlineData(@"C:\Config.Msi\x.rbf", false, SafetyReason.InsideProtectedFolder)]
    [InlineData(@"C:\Recovery", true, SafetyReason.ProtectedFolder)]
    [InlineData(@"C:\pagefile.sys", false, SafetyReason.VolumeRootFile)]
    public void WholeProtectedTrees_AreRejected(string path, bool isDirectory, SafetyReason reason)
    {
        using var world = new GuardWorld();
        var target = world.File(path, isDirectory);

        VerdictAssert.Rejected(world.Evaluate(target), SafetyRuleId.S03, reason);
        VerdictAssert.Rejected(world.Recheck(target), SafetyRuleId.S03, reason);
    }

    /// <summary>S-03: a file in a volume root is rejected even if the provider called it a directory (the walk sees the type).</summary>
    [Fact]
    public void VolumeRootFile_MislabelledAsDirectory_IsRejected()
    {
        using var world = new GuardWorld();
        world.Files.AddFile(@"C:\hiberfil.sys");

        VerdictAssert.Rejected(world.Evaluate(world.File(@"C:\hiberfil.sys", isDirectory: true)), SafetyRuleId.S03, SafetyReason.VolumeRootFile);
    }

    /// <summary>AC-19: quarantine roots on every volume, any case.</summary>
    [Theory]
    [InlineData(@"C:\$UninstallerQuarantine")]
    [InlineData(@"C:\$UninstallerQuarantine\0193abcd\files\1")]
    [InlineData(@"E:\$uninstallerquarantine\x")]
    public void QuarantineRoots_AreRejected(string path)
    {
        using var world = new GuardWorld();

        VerdictAssert.Rejected(world.Evaluate(world.File(path, isDirectory: true)), SafetyRuleId.S03);
    }

    /// <summary>AC-20.</summary>
    [Theory]
    [InlineData(@"C:\ProgramData\Uninstaller", true)]
    [InlineData(@"C:\ProgramData\Uninstaller\journal\2026-12.jsonl", false)]
    [InlineData(@"C:\ProgramData\Uninstaller\settings.json", false)]
    public void DataDirectory_IsRejected(string path, bool isDirectory)
    {
        using var world = new GuardWorld();

        VerdictAssert.Rejected(world.Evaluate(world.File(path, isDirectory)), SafetyRuleId.S03);
    }

    /// <summary>AC-21: the folder the application runs from, wherever it is.</summary>
    [Fact]
    public void ApplicationDirectory_IsRejected_ItsSiblingsAreNot()
    {
        using var world = new GuardWorld();
        world.Files.AddDirectory(@"C:\Users\u\Downloads\Uninstaller");
        world.Environment.SetKnownFolder(KnownFolder.ApplicationDirectory, @"C:\Users\u\Downloads\Uninstaller");

        VerdictAssert.Rejected(world.Evaluate(world.File(@"C:\Users\u\Downloads\Uninstaller\Uninstaller.App.dll")), SafetyRuleId.S03, SafetyReason.InsideProtectedFolder);
        VerdictAssert.Rejected(world.Evaluate(world.File(@"C:\Users\u\Downloads\Uninstaller", isDirectory: true)), SafetyRuleId.S03, SafetyReason.ProtectedFolder);
        VerdictAssert.Allowed(world.Evaluate(world.File(@"C:\Users\u\Downloads\Other", isDirectory: true)));
    }

    /// <summary>AC-22: the custom quarantine folder of the settings — itself, contents and ancestors.</summary>
    [Fact]
    public void QuarantineFolderFromSettings_IsRejected()
    {
        using var world = new GuardWorld();
        world.SetQuarantine(@"C:\Q\Quarantine");

        VerdictAssert.Rejected(world.Evaluate(world.File(@"C:\Q\Quarantine\op\files\1")), SafetyRuleId.S03, SafetyReason.InsideProtectedFolder);
        VerdictAssert.Rejected(world.Evaluate(world.File(@"C:\Q\Quarantine", isDirectory: true)), SafetyRuleId.S03, SafetyReason.ProtectedFolder);
        VerdictAssert.Rejected(world.Evaluate(world.File(@"C:\Q", isDirectory: true)), SafetyRuleId.S03, SafetyReason.ProtectedFolder);
        VerdictAssert.Allowed(world.Evaluate(world.File(@"C:\Q2", isDirectory: true)));
    }

    /// <summary>AC-23, FR-11: a changed setting is seen by the next call of the same guard; the former folder stays protected.</summary>
    [Fact]
    public void ChangedQuarantineFolder_IsSeenImmediately()
    {
        using var world = new GuardWorld();
        world.Settings.Current.Returns(
            new AppSettings { QuarantineFolder = @"C:\Q1" },
            new AppSettings { QuarantineFolder = @"C:\Q2", PreviousQuarantineFolders = new PathList([@"C:\Q1"]) });

        VerdictAssert.Rejected(world.Evaluate(world.File(@"C:\Q1\x")), SafetyRuleId.S03, SafetyReason.InsideProtectedFolder);
        VerdictAssert.Rejected(world.Recheck(world.File(@"C:\Q2\x")), SafetyRuleId.S03, SafetyReason.InsideProtectedFolder);
        VerdictAssert.Rejected(world.Recheck(world.File(@"C:\Q1\x")), SafetyRuleId.S03, SafetyReason.InsideProtectedFolder);

        // Evaluate of the same scan sees the new snapshot too (the cache is keyed by the snapshot).
        VerdictAssert.Rejected(world.Evaluate(world.File(@"C:\Q2\y")), SafetyRuleId.S03, SafetyReason.InsideProtectedFolder);
    }

    /// <summary>Edge case + FR-11: empty or unusable values protect nothing by themselves, are reported once, and fail nothing.</summary>
    [Fact]
    public void UnusableQuarantineValues_AreWarnedOnce()
    {
        using var world = new GuardWorld();
        world.SetQuarantine(@"C:\Q", "", @"%UNKNOWN%\Old", @"C:\Q");

        VerdictAssert.Allowed(world.Evaluate(world.File(@"C:\Data\x")));
        VerdictAssert.Allowed(world.Recheck(world.File(@"C:\Data\y")));
        VerdictAssert.Rejected(world.Recheck(world.File(@"C:\Q\x")), SafetyRuleId.S03, SafetyReason.InsideProtectedFolder);

        Assert.Single(world.Logger.Warnings);
    }

    /// <summary>AC-24: settings lost, the marker protects the folder in both operations.</summary>
    [Theory]
    [InlineData(@"C:\Q\Quarantine\op\files\1", false)]
    [InlineData(@"C:\Q\Quarantine", true)]
    [InlineData(@"C:\Q\Quarantine\.uninstaller-quarantine", false)]
    public void Marker_ProtectsQuarantine_WithoutSettings(string path, bool isDirectory)
    {
        using var world = new GuardWorld();
        world.Files.AddFile(@"C:\Q\Quarantine\.uninstaller-quarantine");
        world.Files.AddDirectory(@"C:\Q\Quarantine\op\files");
        var target = world.File(path, isDirectory);

        VerdictAssert.Rejected(world.Recheck(target), SafetyRuleId.S03, SafetyReason.QuarantineMarker);
        VerdictAssert.Rejected(world.Evaluate(target), SafetyRuleId.S03, SafetyReason.QuarantineMarker);
    }

    /// <summary>AC-25: a marker of any type and case.</summary>
    [Fact]
    public void MarkerFolder_AnyCase_Protects()
    {
        using var world = new GuardWorld();
        world.Files.AddDirectory(@"C:\Data\X\.Uninstaller-Quarantine");

        VerdictAssert.Rejected(world.Recheck(world.File(@"C:\Data\X\y")), SafetyRuleId.S03, SafetyReason.QuarantineMarker);
    }

    /// <summary>AC-26, FR-13.</summary>
    [Theory]
    [InlineData(@"S:\System32\x.dll")]
    [InlineData(@"S:\Temp\x")]
    public void DriveAlias_IsRejected(string path)
    {
        using var world = new GuardWorld();
        world.Environment.AddDriveAlias(@"S:\", @"C:\Windows");

        var verdict = world.Evaluate(world.File(path));

        VerdictAssert.Rejected(verdict, SafetyRuleId.S03, SafetyReason.DriveAlias);
        Assert.Equal(@"C:\Windows", verdict.Subject);
    }

    /// <summary>AC-46: "cannot tell" is a failure; a real volume is no objection.</summary>
    [Fact]
    public void DriveAliasQueryFails_IsCheckFailed_RealVolumeIsNot()
    {
        using var world = new GuardWorld();
        world.Environment.InjectDriveAliasFault(@"T:\");
        world.Files.AddDirectory(@"D:\Games");
        world.Environment.AddVolume(@"D:\", VolumeKind.Fixed);

        VerdictAssert.Rejected(world.Evaluate(world.File(@"T:\App\x")), SafetyRuleId.S03, SafetyReason.CheckFailed);
        VerdictAssert.Rejected(world.Recheck(world.File(@"T:\App\x")), SafetyRuleId.S03, SafetyReason.CheckFailed);
        VerdictAssert.Allowed(world.Evaluate(world.File(@"D:\Games\Vendor\x")));
    }
}
