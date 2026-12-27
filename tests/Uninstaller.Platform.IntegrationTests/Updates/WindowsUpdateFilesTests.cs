using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.IntegrationTests.Sandbox;
using Uninstaller.Platform.Updates;

namespace Uninstaller.Platform.IntegrationTests.Updates;

/// <summary>ADR-016 p.5 on real files in the S-17 sandbox; nothing is started.</summary>
public sealed class WindowsUpdateFilesTests : SandboxTestBase
{
    private readonly WindowsUpdateFiles _files = new();

    [Fact]
    public void CreateNew_NeverOverwrites_PinnedFile_CannotBeChangedRenamedOrDeleted()
    {
        var path = Path.Combine(Sandbox.Directory, "Uninstaller-setup-2.0.0.exe");
        using (var output = _files.CreateNew(path))
        {
            output.Write([1, 2, 3]);
        }

        Assert.Equal(IoErrorKind.AlreadyExists, Assert.Throws<SystemIoException>(() => _files.CreateNew(path)).Kind);

        using (var pin = _files.OpenPinned(path))
        {
            var content = new MemoryStream();
            pin.Content.CopyTo(content);
            Assert.Equal([1, 2, 3], content.ToArray());
            Assert.Throws<IOException>(() => File.WriteAllBytes(path, [9]));
            Assert.Throws<IOException>(() => File.Delete(path));
            Assert.Throws<IOException>(() => File.Move(path, path + ".moved"));
            Assert.Equal([1, 2, 3], Sandbox.FileSystem.ReadAllBytes(path));
        }

        File.Delete(path);
    }

    [Fact]
    public void LinksAndDirectoriesAreRefused()
    {
        var target = Path.Combine(Sandbox.Directory, "target");
        Directory.CreateDirectory(target);
        File.WriteAllBytes(Path.Combine(target, "p.exe"), [1]);
        var junction = Path.Combine(Sandbox.Directory, "junction");
        RawSetup.CreateJunction(junction, target);

        Assert.Equal(IoErrorKind.LinkInPath, Assert.Throws<SystemIoException>(() => _files.OpenPinned(Path.Combine(junction, "p.exe"))).Kind);
        Assert.Equal(IoErrorKind.LinkInPath, Assert.Throws<SystemIoException>(() => _files.CreateNew(Path.Combine(junction, "q.exe"))).Kind);
        Assert.Throws<SystemIoException>(() => _files.OpenPinned(junction));
        Assert.Throws<SystemIoException>(() => _files.OpenPinned(target));
    }

    [Fact]
    public void FileWithTwoHardLinks_IsRefused()
    {
        var path = Path.Combine(Sandbox.Directory, "p.exe");
        File.WriteAllBytes(path, [1]);
        Qa.QaRaw.CreateHardLink(Path.Combine(Sandbox.Directory, "other.exe"), path);

        Assert.Equal(IoErrorKind.WrongEntryType, Assert.Throws<SystemIoException>(() => _files.OpenPinned(path)).Kind);
    }

    [Fact]
    public void Transport_NeverFollowsRedirectsOrSendsCookies()
    {
        using var handler = HttpUpdateTransport.CreateHandler();

        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.Equal(System.Net.DecompressionMethods.None, handler.AutomaticDecompression);
        Assert.Null(handler.ActivityHeadersPropagator);
    }
}
