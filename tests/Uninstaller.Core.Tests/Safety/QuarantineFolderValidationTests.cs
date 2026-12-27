using NSubstitute;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Safety;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Safety;

/// <summary>F-008 FR-23: may a folder be the quarantine folder of the system volume.</summary>
public sealed class QuarantineFolderValidationTests
{
    /// <summary>AC-38.</summary>
    [Theory]
    [InlineData(@"D:\Q", SafetyRuleId.S03, SafetyReason.NotOnSystemVolume)]
    [InlineData(@"\\srv\share\Q", SafetyRuleId.S03, SafetyReason.NotOnSystemVolume)]
    [InlineData(@"C:\", SafetyRuleId.S03, SafetyReason.ProtectedFolder)]
    [InlineData(@"C:\Windows\Q", SafetyRuleId.S03, SafetyReason.InsideProtectedFolder)]
    [InlineData(@"C:\Program Files", SafetyRuleId.S03, SafetyReason.ProtectedFolder)]
    [InlineData(@"C:\Users", SafetyRuleId.S03, SafetyReason.ProtectedFolder)]
    [InlineData(@"C:\Users\u", SafetyRuleId.S03, SafetyReason.ProtectedFolder)]
    [InlineData(@"C:\ProgramData\Uninstaller\Q", SafetyRuleId.S03, SafetyReason.InsideProtectedFolder)]
    [InlineData(@"C:\Program Files\WindowsApps\Q", SafetyRuleId.S03, SafetyReason.InsideProtectedFolder)]
    [InlineData(@"C:\Program Files\Uninstaller\Q", SafetyRuleId.S03, SafetyReason.InsideProtectedFolder)]
    [InlineData(@"%UNKNOWN%\Q", SafetyRuleId.S19, SafetyReason.NotNormalizable)]
    [InlineData(@"C:\Link\Q", SafetyRuleId.S13, SafetyReason.ReparsePointInPath)]
    [InlineData(@"C:\Link", SafetyRuleId.S13, SafetyReason.TargetIsReparsePoint)]
    [InlineData(@"C:\Q\Quarantine\sub", SafetyRuleId.S03, SafetyReason.InsideQuarantine)]
    [InlineData(@"C:\Q", SafetyRuleId.S03, SafetyReason.ProtectedFolder)]
    [InlineData(@"C:\Marked\Q", SafetyRuleId.S03, SafetyReason.InsideQuarantine)]
    public void InvalidFolders_AreRejected(string candidate, SafetyRuleId rule, SafetyReason reason)
    {
        using var world = new GuardWorld();
        world.Files.AddJunction(@"C:\Link", @"C:\Windows");
        world.Files.AddFile(@"C:\Marked\.uninstaller-quarantine");
        world.SetQuarantine(@"C:\Q\Quarantine");

        VerdictAssert.Rejected(world.Guard.ValidateQuarantineFolder(candidate), rule, reason);
    }

    /// <summary>AC-39: back to the previous or the default folder; ordinary folders.</summary>
    [Theory]
    [InlineData(@"C:\Q1")]
    [InlineData(@"C:\$UninstallerQuarantine")]
    [InlineData(@"C:\Q3")]
    [InlineData(@"C:\Program Files\Q")]
    [InlineData(@"C:\Q2")]
    public void ValidFolders_AreAllowed(string candidate)
    {
        using var world = new GuardWorld();
        world.SetQuarantine(@"C:\Q2", @"C:\Q1");

        var verdict = world.Guard.ValidateQuarantineFolder(candidate);

        VerdictAssert.Allowed(verdict);
    }

    /// <summary>S-13 applies even when returning to a known folder.</summary>
    [Fact]
    public void PreviousFolderBecameJunction_IsRejected()
    {
        using var world = new GuardWorld();
        world.Files.AddJunction(@"C:\Q1", @"C:\Windows");
        world.SetQuarantine(@"C:\Q2", @"C:\Q1");

        VerdictAssert.Rejected(world.Guard.ValidateQuarantineFolder(@"C:\Q1"), SafetyRuleId.S13, SafetyReason.TargetIsReparsePoint);
    }

    /// <summary>AC-47: the FR-23 exception never lifts S-03 — a corrupted current folder is still not a quarantine.</summary>
    [Theory]
    [InlineData(@"C:\Windows", SafetyReason.ProtectedFolder)]
    [InlineData(@"C:\Windows\Q", SafetyReason.InsideProtectedFolder)]
    [InlineData(@"C:\Users\u", SafetyReason.ProtectedFolder)]
    [InlineData(@"C:\Users", SafetyReason.ProtectedFolder)]
    [InlineData(@"C:\ProgramData\Uninstaller", SafetyReason.ProtectedFolder)]
    [InlineData(@"C:\ProgramData", SafetyReason.ProtectedFolder)]
    [InlineData(@"C:\Program Files", SafetyReason.ProtectedFolder)]
    [InlineData(@"C:\", SafetyReason.ProtectedFolder)]
    [InlineData(@"C:\$Recycle.Bin", SafetyReason.ProtectedFolder)]
    public void CurrentFolderInProtectedLocation_IsRejected(string current, SafetyReason reason)
    {
        using var world = new GuardWorld();
        world.SetQuarantine(current);

        VerdictAssert.Rejected(world.Guard.ValidateQuarantineFolder(current), SafetyRuleId.S03, reason);
    }

    /// <summary>AC-47: the same for previous folders.</summary>
    [Theory]
    [InlineData(@"C:\Windows")]
    [InlineData(@"C:\Users\u")]
    public void PreviousFolderInProtectedLocation_IsRejected(string previous)
    {
        using var world = new GuardWorld();
        world.SetQuarantine(@"C:\Q2", @"C:\Windows", @"C:\Users\u");

        VerdictAssert.Rejected(world.Guard.ValidateQuarantineFolder(previous), SafetyRuleId.S03, SafetyReason.ProtectedFolder);
    }

    /// <summary>AC-47: S-13 for the current folder.</summary>
    [Fact]
    public void CurrentFolderBehindJunction_IsRejected()
    {
        using var world = new GuardWorld();
        world.Files.AddJunction(@"C:\Q", @"C:\Windows");
        world.SetQuarantine(@"C:\Q\Quarantine");

        VerdictAssert.Rejected(world.Guard.ValidateQuarantineFolder(@"C:\Q\Quarantine"), SafetyRuleId.S13, SafetyReason.ReparsePointInPath);
    }

    /// <summary>AC-47: the default folder is exempt from the "$*" row only, and only itself.</summary>
    [Fact]
    public void DefaultFolder_ExemptFromDollarRowOnly()
    {
        using var world = new GuardWorld();
        world.Files.AddDirectory(@"C:\$UninstallerQuarantine");
        world.SetQuarantine(@"C:\$UninstallerQuarantine");

        VerdictAssert.Allowed(world.Guard.ValidateQuarantineFolder(@"C:\$UninstallerQuarantine"));
        VerdictAssert.Rejected(world.Guard.ValidateQuarantineFolder(@"C:\$UninstallerQuarantine\sub"), SafetyRuleId.S03, SafetyReason.InsideQuarantine);

        world.SetQuarantine(@"C:\Q2");
        VerdictAssert.Rejected(world.Guard.ValidateQuarantineFolder(@"C:\$UninstallerQuarantine\sub"), SafetyRuleId.S03, SafetyReason.InsideProtectedFolder);
        VerdictAssert.Rejected(world.Guard.ValidateQuarantineFolder(@"C:\$UninstallerQuarantine2"), SafetyRuleId.S03, SafetyReason.ProtectedFolder);
    }

    /// <summary>Whatever cannot be found out is a refusal, never "allowed" and never an exception.</summary>
    [Theory]
    [InlineData("settings", SafetyRuleId.S03, SafetyReason.CheckFailed)]
    [InlineData("windowsFolder", SafetyRuleId.S03, SafetyReason.CheckFailed)]
    [InlineData("listing", SafetyRuleId.S13, SafetyReason.CheckFailed)]
    [InlineData("replacedByALink", SafetyRuleId.S13, SafetyReason.ReparsePointInPath)]
    [InlineData("caseTwins", SafetyRuleId.S19, SafetyReason.AmbiguousCaseName)]
    public void Doubt_IsARefusal(string doubt, SafetyRuleId rule, SafetyReason reason)
    {
        using var world = new GuardWorld();
        world.Files.AddDirectory(@"C:\Data\Q");
        switch (doubt)
        {
            case "settings":
                world.Settings.Current.Returns(_ => throw new InvalidOperationException("Not loaded."));
                break;
            case "windowsFolder":
                world.Environment.SetKnownFolder(Core.Abstractions.KnownFolder.Windows, null);
                break;
            case "listing":
                world.Files.InjectFault(FakeFileSystemOperation.EnumerateDirectory, @"C:\Data", Core.Abstractions.IoErrorKind.AccessDenied);
                break;
            case "replacedByALink":
                world.Files.InjectFault(FakeFileSystemOperation.EnumerateDirectory, @"C:\Data", Core.Abstractions.IoErrorKind.WrongEntryType);
                break;
            default:
                world.Files.AddCaseSensitiveDirectory(@"C:\Twins").AddDirectory(@"C:\Twins\Q").AddDirectory(@"C:\Twins\q");
                break;
        }

        VerdictAssert.Rejected(world.Guard.ValidateQuarantineFolder(doubt == "caseTwins" ? @"C:\Twins\Q" : @"C:\Data\Q"), rule, reason);
    }

    [Fact]
    public void Failure_IsCheckFailed_NoException()
    {
        using var world = new GuardWorld();
        world.Environment.SetKnownFolder(Core.Abstractions.KnownFolder.SystemDrive, null);

        VerdictAssert.Rejected(world.Guard.ValidateQuarantineFolder(@"C:\Q3"), SafetyRuleId.S03, SafetyReason.CheckFailed);
        Assert.Equal(PathRejectReason.None, world.Guard.ValidateQuarantineFolder(@"C:\Q3").PathReason);
    }
}
