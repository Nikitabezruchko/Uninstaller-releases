using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Msi;

namespace Uninstaller.Core.Tests.Programs;

/// <summary>F-018 AC-1…AC-5 and the boundaries of FR-1/FR-2. Pure function, no system (S-17).</summary>
public sealed class MsiProductCodeRecognizerTests
{
    private const string Guid1 = "{A1B2C3D4-0000-1111-2222-333344445555}";

    private static ProgramData Cmd(string? uninstall = null, string? modify = null, bool windowsInstaller = false) => new()
    {
        UninstallString = uninstall is null ? null : new RegText(uninstall, false),
        ModifyPath = modify is null ? null : new RegText(modify, false),
        WindowsInstaller = windowsInstaller,
    };

    [Fact]
    public void WindowsInstallerFlag_AndGuidKeyName_GivesUppercaseCode() // AC-1
    {
        Assert.Equal("{1234ABCD-0000-1111-2222-333344445555}", MsiProductCodeRecognizer.Recognize("{1234abcd-0000-1111-2222-333344445555}", Cmd(windowsInstaller: true)));
    }

    [Fact]
    public void GuidKeyNameWithoutFlag_IsNotMsi() => Assert.Null(MsiProductCodeRecognizer.Recognize(Guid1, Cmd()));

    [Fact]
    public void FlagWithNonGuidKeyName_IsNotMsi() => // AC-4
        Assert.Null(MsiProductCodeRecognizer.Recognize("FooApp", Cmd(@"""C:\Foo\unins000.exe""", windowsInstaller: true)));

    [Theory]
    [InlineData("MsiExec.exe /X{a1b2c3d4-0000-1111-2222-333344445555}")] // AC-2
    [InlineData("MsiExec.exe /I{A1B2C3D4-0000-1111-2222-333344445555}")]
    [InlineData("msiexec /x {A1B2C3D4-0000-1111-2222-333344445555} /qn")]
    [InlineData("msiexec.exe /qn /i {A1B2C3D4-0000-1111-2222-333344445555}")]
    [InlineData(@"""C:\Windows\System32\msiexec.exe"" /X ""{A1B2C3D4-0000-1111-2222-333344445555}""")]
    [InlineData(@"C:\Windows\system32\MSIEXEC.EXE /x{A1B2C3D4-0000-1111-2222-333344445555}")]
    public void MsiExecCommand_GivesUppercaseCode(string command)
    {
        Assert.Equal(Guid1, MsiProductCodeRecognizer.Recognize("Foo", Cmd(command)));
    }

    [Fact]
    public void ModifyPath_IsUsedWhenUninstallStringIsNotMsi() =>
        Assert.Equal(Guid1, MsiProductCodeRecognizer.Recognize("Foo", Cmd(@"""C:\Foo\unins000.exe""", "MsiExec.exe /I" + Guid1)));

    [Theory]
    [InlineData(@"""C:\Program Files\Foo\unins000.exe""")] // AC-3
    [InlineData("MsiExec.exe /X{not-a-guid}")] // AC-5
    [InlineData("MsiExec.exe /X{A1B2C3D400001111222233334444555}")] // no dashes
    [InlineData("MsiExec.exe /X A1B2C3D4-0000-1111-2222-333344445555")] // no braces
    [InlineData("MsiExec.exe /X")]
    [InlineData("MsiExec.exe /qn")]
    [InlineData(@"C:\Foo\setup.exe /X{A1B2C3D4-0000-1111-2222-333344445555}")] // not msiexec
    [InlineData("MsiExec.exe /f{A1B2C3D4-0000-1111-2222-333344445555}")] // repair, not /I|/X
    public void NotMsi(string command) => Assert.Null(MsiProductCodeRecognizer.Recognize("Foo", Cmd(command)));

    [Fact]
    public void SeveralGuids_FirstAfterSwitchWins() =>
        Assert.Equal(Guid1, MsiProductCodeRecognizer.Recognize("Foo", Cmd("msiexec /X" + Guid1 + " /I{FFFFFFFF-0000-1111-2222-333344445555}")));

    [Fact]
    public void FirstSwitchWithBadGuid_DoesNotFallThroughToTheNextOne() =>
        Assert.Null(MsiProductCodeRecognizer.Recognize("Foo", Cmd("msiexec /X{bad} /I" + Guid1)));
}
