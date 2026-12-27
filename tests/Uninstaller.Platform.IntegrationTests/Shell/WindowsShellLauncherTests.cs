using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.IntegrationTests.Sandbox;
using Uninstaller.Platform.Shell;

namespace Uninstaller.Platform.IntegrationTests.Shell;

/// <summary>P-10: the launcher refuses what must never be started. Every refusal happens BEFORE ShellExecute, so nothing is launched (S-17).</summary>
public sealed class WindowsShellLauncherTests : SandboxTestBase
{
    private WindowsShellLauncher Launcher() => new(Sandbox.FileSystem);

    [Fact]
    public void OpenFolder_RefusesAFile_AMissingFolderAndARelativePath()
    {
        var file = Path.Combine(Sandbox.Directory, "tool.exe");
        File.WriteAllText(file, "not a program");

        Assert.Equal(IoErrorKind.WrongEntryType, Assert.Throws<SystemIoException>(() => Launcher().OpenFolder(file)).Kind);
        Assert.Equal(IoErrorKind.NotFound, Assert.Throws<SystemIoException>(() => Launcher().OpenFolder(Path.Combine(Sandbox.Directory, "missing"))).Kind);
        Assert.Equal(IoErrorKind.InvalidPath, Assert.Throws<SystemIoException>(() => Launcher().OpenFolder(@"..\tool")).Kind);
    }

    [Fact]
    public void OpenFolder_RefusesALink()
    {
        var target = Path.Combine(Sandbox.Directory, "target");
        Directory.CreateDirectory(target);
        var link = Path.Combine(Sandbox.Directory, "link");
        RawSetup.CreateJunction(link, target);

        Assert.Equal(IoErrorKind.WrongEntryType, Assert.Throws<SystemIoException>(() => Launcher().OpenFolder(link)).Kind);
    }

    [Theory]
    [InlineData("file:///C:/Windows/System32/cmd.exe")]
    [InlineData("ftp://example.com/x")]
    [InlineData("javascript:alert(1)")]
    [InlineData("https://user:pw@example.com/")]
    public void OpenUrl_RefusesAnythingButPlainHttpAndHttps(string url)
    {
        Assert.Equal(IoErrorKind.InvalidPath, Assert.Throws<SystemIoException>(() => Launcher().OpenUrl(new Uri(url))).Kind);
    }
}
