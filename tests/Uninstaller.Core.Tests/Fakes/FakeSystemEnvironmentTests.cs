using Uninstaller.Core.Abstractions;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Fakes;

public sealed class FakeSystemEnvironmentTests
{
    [Fact]
    public void Expand_UnknownVariable_KeptLiterally()
    {
        ISystemEnvironment environment = new FakeSystemEnvironment().SetVariable("ProgramData", @"C:\ProgramData");

        Assert.Equal(@"C:\ProgramData\%FOO%\x", environment.ExpandEnvironmentVariables(@"%ProgramData%\%FOO%\x"));
    }

    [Theory]
    [InlineData("%programdata%", @"C:\ProgramData")]
    [InlineData("no variables", "no variables")]
    [InlineData("100%", "100%")]
    [InlineData("%EMPTY%x", "x")]
    [InlineData("%FOO%%ProgramData%", @"%FOO%C:\ProgramData")]
    [InlineData("%A%%B%", "1%B%")]
    [InlineData("%NESTED%", "%ProgramData%")]
    public void Expand_EdgeCases(string input, string expected)
    {
        var environment = new FakeSystemEnvironment()
            .SetVariable("ProgramData", @"C:\ProgramData")
            .SetVariable("EMPTY", string.Empty)
            .SetVariable("A", "1")
            .SetVariable("NESTED", "%ProgramData%");

        Assert.Equal(expected, environment.ExpandEnvironmentVariables(input));
    }

    [Fact]
    public void RemoveVariable_MakesItUnknown()
    {
        var environment = new FakeSystemEnvironment().SetVariable("X", "1").RemoveVariable("x");

        Assert.Equal("%X%", environment.ExpandEnvironmentVariables("%X%"));
    }

    [Fact]
    public void GetKnownFolder_Missing_ReturnsNull()
    {
        ISystemEnvironment environment = new FakeSystemEnvironment().SetKnownFolder(KnownFolder.LocalAppData, @"C:\Users\u\AppData\Local");

        Assert.Null(environment.GetKnownFolder(KnownFolder.LocalAppDataLow));
        Assert.Equal(@"C:\Users\u\AppData\Local", environment.GetKnownFolder(KnownFolder.LocalAppData));
    }

    [Fact]
    public void GetKnownFolder_SetToNull_IsMissing()
    {
        var environment = new FakeSystemEnvironment()
            .SetKnownFolder(KnownFolder.Downloads, @"C:\Users\u\Downloads")
            .SetKnownFolder(KnownFolder.Downloads, null);

        Assert.Null(environment.GetKnownFolder(KnownFolder.Downloads));
    }

    [Fact]
    public void GetKnownFolder_Undefined_Throws()
    {
        ISystemEnvironment environment = new FakeSystemEnvironment();

        Assert.Throws<ArgumentOutOfRangeException>(() => environment.GetKnownFolder(default));
    }

    [Fact]
    public void GetVolumeForPath_RemovableAndNetwork()
    {
        ISystemEnvironment environment = new FakeSystemEnvironment()
            .AddVolume(@"C:\", VolumeKind.Fixed, isSystem: true)
            .AddVolume(@"E:\", VolumeKind.Removable, "FAT32")
            .AddVolume(@"\\srv\share\", VolumeKind.Network, fileSystem: null);

        var removable = environment.GetVolumeForPath(@"E:\Games\x.exe");
        var network = environment.GetVolumeForPath(@"\\srv\share\a");

        Assert.Equal(new VolumeInfo(@"E:\", VolumeKind.Removable, "FAT32", false), removable);
        Assert.Equal(new VolumeInfo(@"\\srv\share\", VolumeKind.Network, null, false), network);
        Assert.True(environment.GetVolumes().Single(v => v.RootPath == @"C:\").IsSystem);
        Assert.Single(environment.GetVolumes(), v => v.IsSystem);
    }

    [Fact]
    public void GetVolumeForPath_SegmentBoundaryAndCase()
    {
        ISystemEnvironment environment = new FakeSystemEnvironment()
            .AddVolume(@"\\srv\share\", VolumeKind.Network)
            .AddVolume(@"C:\", VolumeKind.Fixed);

        Assert.Null(environment.GetVolumeForPath(@"\\srv\shareX\a"));
        Assert.Equal(@"\\srv\share\", environment.GetVolumeForPath(@"\\SRV\Share")!.RootPath);
        Assert.Equal(@"C:\", environment.GetVolumeForPath(@"c:\x")!.RootPath);
        Assert.Null(environment.GetVolumeForPath(@"D:\x"));
    }

    [Fact]
    public void CurrentUserSid_DefaultAndSettable()
    {
        var environment = new FakeSystemEnvironment();
        Assert.StartsWith("S-1-5-21-", environment.CurrentUserSid, StringComparison.Ordinal);

        environment.SetCurrentUserSid("S-1-5-21-1-2-3-500");

        Assert.Equal("S-1-5-21-1-2-3-500", ((ISystemEnvironment)environment).CurrentUserSid);
    }

    [Fact]
    public void GetDriveAliasTarget_Subst_ReturnsTarget_RealVolume_Null()
    {
        ISystemEnvironment environment = new FakeSystemEnvironment()
            .AddVolume(@"C:\", VolumeKind.Fixed, isSystem: true)
            .AddDriveAlias(@"s:\", @"C:\Windows\System32");

        Assert.Equal(@"C:\Windows\System32", environment.GetDriveAliasTarget(@"S:\"));
        Assert.Null(environment.GetDriveAliasTarget(@"C:\"));
        Assert.Null(environment.GetDriveAliasTarget(@"Z:\"));
    }

    [Theory]
    [InlineData("S:")]
    [InlineData(@"S:\x")]
    [InlineData(@"\\srv\share\")]
    [InlineData("")]
    public void GetDriveAliasTarget_NotADriveRoot_ArgumentException(string driveRoot) =>
        Assert.Throws<ArgumentException>(() => new FakeSystemEnvironment().GetDriveAliasTarget(driveRoot));

    [Fact]
    public void GetVolumeForPath_UnderFolderVolume_SameShape()
    {
        // F-003 AC-30 / FR-27, fake side: a volume mounted into a folder is the volume for paths under it, root = folder + '\'.
        ISystemEnvironment environment = new FakeSystemEnvironment()
            .AddVolume(@"C:\", VolumeKind.Fixed, isSystem: true)
            .AddVolume(@"C:\Sandbox\Mnt\Vol", VolumeKind.Fixed);

        var volume = environment.GetVolumeForPath(@"C:\Sandbox\Mnt\Vol\x\y.txt");

        Assert.Equal(new VolumeInfo(@"C:\Sandbox\Mnt\Vol\", VolumeKind.Fixed, "NTFS", false), volume);
        Assert.Equal(@"C:\", environment.GetVolumeForPath(@"C:\Sandbox\Mnt\Volume2")!.RootPath);
    }
}
