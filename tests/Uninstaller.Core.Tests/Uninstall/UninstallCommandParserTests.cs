using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Registry;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Uninstall;

public sealed class UninstallCommandParserTests
{
    private readonly FakeFileSystem _files = new FakeFileSystem()
        .AddFile(@"C:\Program.exe")
        .AddFile(@"C:\Program Files\App.exe")
        .AddFile(@"C:\Program Files\App.exe X\uninstall.exe")
        .AddFile(@"C:\Program Files\App X\uninstall.exe")
        .AddFile(@"C:\Windows\System32\MsiExec.exe")
        .AddFile(@"C:\Windows\System32\RunDll32.exe")
        .AddFile(@"C:\Windows\Fallback.exe")
        .AddFile(@"C:\Tools\NotSystem.exe")
        .AddFile(@"C:\App\remove.bat")
        .AddDirectory(@"C:\App\folder.exe");

    private readonly FakeSystemEnvironment _env = new FakeSystemEnvironment()
        .SetKnownFolder(KnownFolder.Windows, @"C:\Windows")
        .SetVariable("PATH", @"C:\Tools")
        .SetVariable("EMPTY", "")
        .SetVariable("ProgramFiles", @"C:\Program Files");

    internal static InstalledProgram Program(string? command)
    {
        var data = new ProgramData
        {
            KeyName = "X", UninstallString = command is null ? null : new RegText(command, false),
            QuietUninstallString = new RegText("Fallback.exe", false), Version = "2", Publisher = "Vendor",
        };
        var origin = new UninstallKeyOrigin(RegistryHive.LocalMachine, RegistryView.Registry32, "X");
        return new(new("X"), "App", RegistryProgramSource.SourceId, data, [origin.PhysicalPath], ProgramTraits.None, InstallPathState.NoPaths);
    }

    [Theory]
    [InlineData(@"  ""C:\Program Files\App X\uninstall.exe""   /SILENT  /LOG ""a b""  ", @"C:\Program Files\App X\uninstall.exe", @"/SILENT  /LOG ""a b""")]
    [InlineData(@"C:\Program Files\App X\uninstall.exe /S", @"C:\Program Files\App X\uninstall.exe", "/S")]
    [InlineData(@"C:\Program Files\App.exe X\uninstall.exe", @"C:\Program Files\App.exe", @"X\uninstall.exe")]
    [InlineData(@"""%ProgramFiles%\App X\uninstall.exe""  ", @"C:\Program Files\App X\uninstall.exe", "")]
    [InlineData("MsiExec.exe /I{X}", @"C:\Windows\System32\MsiExec.exe", "/I{X}")]
    [InlineData(@"RunDll32 C:\PROGRA~1\App\x.dll,F", @"C:\Windows\System32\RunDll32.exe", @"C:\PROGRA~1\App\x.dll,F")]
    [InlineData("Fallback", @"C:\Windows\Fallback.exe", "")]
    public void ResolvesOnlyExplicitExeOrSystemName(string raw, string path, string arguments)
    {
        Assert.Null(new UninstallCommandParser(_files, _env).Parse(Program(raw), out var command));
        Assert.Equal(new ResolvedUninstallCommand(path, arguments), command);
    }

    [Theory]
    [InlineData(@"NotSystem.exe", NativeReason.MissingFile)]
    [InlineData(@"""C:\App\missing.exe""", NativeReason.MissingFile)]
    [InlineData(@"C:\App\folder.exe", NativeReason.MissingFile)]
    [InlineData(@"""C:\App\remove.bat""", NativeReason.UnsupportedType)]
    [InlineData(@"%UNKNOWN%\uninstall.exe", NativeReason.UnexpandedPath)]
    [InlineData("%EMPTY% Fallback.exe", NativeReason.UnexpandedPath)]
    [InlineData(@"""C:\App\uninstall.exe", NativeReason.InvalidFormat)]
    [InlineData("Fallback.exe\0 arg", NativeReason.InvalidFormat)]
    [InlineData(@"App\uninstall.exe", NativeReason.RelativePath)]
    [InlineData("../Fallback.exe", NativeReason.RelativePath)]
    [InlineData("C:Fallback.exe", NativeReason.RelativePath)]
    public void RejectsUnsafeCommands(string raw, NativeReason reason)
    {
        Assert.Equal(reason, new UninstallCommandParser(_files, _env).Parse(Program(raw), out var command));
        Assert.Null(command);
    }
}
