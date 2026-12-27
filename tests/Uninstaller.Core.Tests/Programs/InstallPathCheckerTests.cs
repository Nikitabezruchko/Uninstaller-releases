using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Programs;

/// <summary>F-017 FR-10 / AC-10…AC-17. Fakes only (S-17).</summary>
public sealed class InstallPathCheckerTests
{
    private readonly FakeSystem _system = FakeSystem.CreateDefault("u");
    private readonly InstallPathChecker _checker;

    public InstallPathCheckerTests()
    {
        _checker = new InstallPathChecker(
            new PathNormalizer(_system.Environment, _system.FileSystem), _system.Environment, _system.FileSystem, new ListLogger<InstallPathChecker>());
    }

    private static RegText T(string value) => new(value, false);

    private InstallPathState Check(string? location = null, string? uninstall = null, string? icon = null) =>
        _checker.CreateSession().Check(new ProgramData
        {
            InstallLocation = location is null ? null : T(location),
            UninstallString = uninstall is null ? null : T(uninstall),
            DisplayIcon = icon is null ? null : T(icon),
        });

    [Fact]
    public void AllPathsMissing_IsMissing() // AC-10
    {
        Assert.Equal(InstallPathState.Missing, Check(@"C:\Apps\Foo", "\"C:\\Apps\\Foo\\unins000.exe\" /x"));
        Assert.True(_system.Mutations.IsEmpty);
    }

    [Fact]
    public void AnyExistingPath_MeansPresent() // AC-11
    {
        _system.FileSystem.AddFile(@"C:\Elsewhere\unins000.exe");

        Assert.Equal(InstallPathState.Present, Check(@"C:\Apps\Foo", "\"C:\\Elsewhere\\unins000.exe\" /x"));
    }

    [Fact]
    public void ProtectedLocation_IsNotEvidence() // AC-12 (S-03)
    {
        Assert.Equal(InstallPathState.Missing, Check(@"C:\Program Files", @"C:\Program Files\Foo\u.exe"));
        Assert.Equal(InstallPathState.NoPaths, Check(@"C:\Program Files"));
        Assert.Equal(InstallPathState.NoPaths, Check(@"C:\"));
        Assert.Equal(InstallPathState.NoPaths, Check(@"C:\Windows\Installer\Foo"));
    }

    [Fact]
    public void RelativeCommand_GivesNoPaths() // AC-13
    {
        Assert.Equal(InstallPathState.NoPaths, Check(uninstall: "MsiExec.exe /X{11111111-2222-3333-4444-555555555555}"));
    }

    [Theory]
    [InlineData(@"%UNKNOWN_VAR%\Foo")] // AC-14 (S-19)
    [InlineData("\"\"")]
    [InlineData("   ")]
    public void UnexpandedOrEmpty_GivesNoPaths(string location) =>
        Assert.Equal(InstallPathState.NoPaths, Check(location));

    [Fact]
    public void DisconnectedVolume_IsNotVerified_AndTheFileSystemIsNotAsked() // AC-15
    {
        Assert.Equal(InstallPathState.NotVerified, Check(@"E:\Games\X"));
        Assert.Equal(0, _system.FileSystem.CallCount(FakeFileSystemOperation.Exists));
    }

    [Theory]
    [InlineData(VolumeKind.Network)] // AC-16
    [InlineData(VolumeKind.Removable)]
    public void NetworkOrRemovableVolume_IsNotVerified_WithoutFileSystemCalls(VolumeKind kind)
    {
        _system.Environment.AddVolume(@"\\nas\apps\", VolumeKind.Network);
        _system.Environment.AddVolume(@"F:\", kind);

        Assert.Equal(InstallPathState.NotVerified, Check(@"\\nas\apps\X"));
        Assert.Equal(InstallPathState.NotVerified, Check(@"F:\X"));
        Assert.Equal(0, _system.FileSystem.CallCount(FakeFileSystemOperation.Exists));
    }

    [Fact]
    public void NotVerifiedPath_WinsOverMissingOne()
    {
        Assert.Equal(InstallPathState.NotVerified, Check(@"E:\Games\X", @"C:\Apps\Foo\u.exe"));
    }

    [Fact]
    public void AccessDeniedOnExists_CountsAsExisting() // AC-17
    {
        _system.FileSystem.InjectFault(FakeFileSystemOperation.Exists, @"C:\Apps\Foo", IoErrorKind.AccessDenied);

        Assert.Equal(InstallPathState.Present, Check(@"C:\Apps\Foo"));
    }

    [Fact]
    public void UnquotedCommand_AnyExecutablePrefixThatExistsMeansPresent()
    {
        _system.FileSystem.AddFile(@"C:\a\u.exe");

        // The longest ".exe" prefix "C:\a\u.exe /r C:\b\x.exe" does not exist, the shorter one does — not "broken" (design P-07).
        Assert.Equal(InstallPathState.Present, Check(uninstall: @"C:\a\u.exe /r C:\b\x.exe"));
        Assert.Equal(InstallPathState.Missing, Check(uninstall: @"C:\c\u.exe /r C:\b\x.exe"));
    }

    [Fact]
    public void UnquotedCommandWithSpacesInPath_IsFound()
    {
        _system.FileSystem.AddFile(@"C:\My Apps\Foo\unins000.exe");

        Assert.Equal(InstallPathState.Present, Check(uninstall: @"C:\My Apps\Foo\unins000.exe /silent"));
    }

    [Theory]
    [InlineData(@"C:\X\app.exe,-101", @"C:\X\app.exe")]
    [InlineData(@"C:\X\app.ico", @"C:\X\app.ico")]
    public void DisplayIcon_CutsOnlyAnIntegerIndex(string icon, string file)
    {
        _system.FileSystem.AddFile(file);

        Assert.Equal(InstallPathState.Present, Check(icon: icon));
    }

    [Fact]
    public void Session_CachesExistenceWithinARefresh()
    {
        var session = _checker.CreateSession();
        var data = new ProgramData { InstallLocation = T(@"C:\Apps\Foo") };

        session.Check(data);
        session.Check(data);

        Assert.Equal(1, _system.FileSystem.CallCount(FakeFileSystemOperation.Exists));
    }
}
