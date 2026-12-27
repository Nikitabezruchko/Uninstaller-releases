using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Size;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Programs;

/// <summary>F-020 AC-3…AC-6, AC-16, AC-17: folder choice and the "never touched" rules. The recording fake proves no access (S-17).</summary>
public sealed class SizeFolderResolverTests
{
    private readonly FakeSystem _system = FakeSystem.CreateDefault("u");
    private readonly RecordingFileSystem _fs;
    private readonly SizeFolderResolver _resolver;
    private readonly InstallPathSession _session;

    public SizeFolderResolverTests()
    {
        _fs = new RecordingFileSystem(_system.FileSystem);
        var normalizer = new PathNormalizer(_system.Environment, _fs);
        _resolver = new SizeFolderResolver(normalizer, _system.Environment, _fs);
        _session = new InstallPathChecker(normalizer, _system.Environment, _fs, new ListLogger<InstallPathChecker>()).CreateSession();
    }

    private string? Resolve(ProgramData data) => _resolver.Resolve(data, _session)?.Value;

    private static RegText T(string text) => new(text, false);

    [Fact]
    public void InstallLocation_IsUsed_WhenItIsAnExistingPlainFolder()
    {
        _system.FileSystem.AddDirectory(@"C:\Apps\Foo");

        Assert.Equal(@"C:\Apps\Foo", Resolve(new ProgramData { InstallLocation = T(@"C:\Apps\Foo") }));
    }

    [Fact]
    public void ProtectedInstallLocation_FallsBackToTheIconFolder() // AC-3
    {
        _system.FileSystem.AddDirectory(@"C:\Program Files\Foo");

        var folder = Resolve(new ProgramData { InstallLocation = T(@"C:\Program Files"), DisplayIcon = T(@"C:\Program Files\Foo\foo.exe,0") });

        Assert.Equal(@"C:\Program Files\Foo", folder);
        Assert.DoesNotContain(_fs.Calls, c => c.Path.Equals(@"C:\Program Files", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void UninstallStringFolder_IsTheLastCandidate()
    {
        _system.FileSystem.AddDirectory(@"C:\Apps\Bar");

        Assert.Equal(@"C:\Apps\Bar", Resolve(new ProgramData { UninstallString = T(@"""C:\Apps\Bar\unins000.exe"" /S") }));
    }

    [Theory]
    [InlineData("")]
    [InlineData(@"%UNKNOWN%\Foo")]
    [InlineData(@"C:\")]
    [InlineData(@"C:\Users\u")]
    [InlineData(@"C:\ProgramData")]
    [InlineData(@"C:\Windows")]
    [InlineData(@"C:\Windows\Installer\{GUID}")]
    [InlineData(@"C:\ProgramData\Package Cache\{GUID}")]
    public void ForbiddenFolders_AreRejected_AndNeverTouched(string location) // AC-4, AC-5, AC-6
    {
        _system.FileSystem.AddDirectory(@"C:\Windows\Installer\{GUID}").AddDirectory(@"C:\ProgramData\Package Cache\{GUID}");

        Assert.Null(Resolve(new ProgramData { InstallLocation = location.Length == 0 ? null : T(location) }));
        Assert.Empty(_fs.Calls);
    }

    [Fact]
    public void WindowsUninstaller_AndPackageCacheSetup_AreNotFolders() // AC-5, AC-6
    {
        _system.FileSystem.AddDirectory(@"C:\ProgramData\Package Cache\{GUID}");

        Assert.Null(Resolve(new ProgramData { UninstallString = T(@"C:\Windows\IsUninst.exe -f""C:\x\Uninst.isu""") }));
        Assert.Null(Resolve(new ProgramData { UninstallString = T(@"""C:\ProgramData\Package Cache\{GUID}\setup.exe"" /uninstall") }));
        Assert.Empty(_fs.Calls);
    }

    [Fact]
    public void NetworkAndRemovableVolumes_AreNeverTouched() // AC-16
    {
        _system.Environment.AddVolume(@"\\nas\x\", VolumeKind.Network).AddVolume(@"E:\", VolumeKind.Removable);

        Assert.Null(Resolve(new ProgramData { InstallLocation = T(@"\\nas\x\Foo") }));
        Assert.Null(Resolve(new ProgramData { InstallLocation = T(@"E:\Foo") }));
        Assert.Empty(_fs.Calls);
    }

    [Fact]
    public void MissingFolder_AndJunction_AreRejected()
    {
        _system.FileSystem.AddJunction(@"C:\Apps\Link", @"C:\Windows");

        Assert.Null(Resolve(new ProgramData { InstallLocation = T(@"C:\Apps\Nope") }));
        Assert.Null(Resolve(new ProgramData { InstallLocation = T(@"C:\Apps\Link") }));
    }

    [Fact]
    public void StoreFolderInsideWindowsApps_IsAllowed_WindowsAppsItselfIsNot() // AC-17
    {
        _system.FileSystem.AddDirectory(@"C:\Program Files\WindowsApps\Contoso.App_1.0.0.0_x64__abc");
        var store = new ProgramData { InstallerType = InstallerType.Store };

        Assert.Equal(
            @"C:\Program Files\WindowsApps\Contoso.App_1.0.0.0_x64__abc",
            Resolve(store with { InstallLocation = T(@"C:\Program Files\WindowsApps\Contoso.App_1.0.0.0_x64__abc") }));
        Assert.Null(Resolve(store with { InstallLocation = T(@"C:\Program Files\WindowsApps") }));
    }

    [Fact]
    public void NonStoreProgramInsideWindowsApps_IsRejected() // the exception is for Store programs only
    {
        _system.FileSystem.AddDirectory(@"C:\Program Files\WindowsApps\Foo");

        Assert.Null(Resolve(new ProgramData { InstallLocation = T(@"C:\Program Files\WindowsApps\Foo") }));
    }

    /// <summary>P-08 R1-4: a rejected (protected) InstallLocation must not become the program's root; the real folder from the executable does.</summary>
    [Fact]
    public void NominalRoot_SkipsJunkInstallLocation_AndTakesTheRealFolder()
    {
        var data = new ProgramData { InstallLocation = T(@"C:\Users\u"), UninstallString = T(@"""C:\Apps\Steam\Game\unins.exe"" /S") };

        Assert.Equal(@"C:\Apps\Steam\Game", _resolver.NominalRoot(data, _session)?.Value);
        Assert.Null(_resolver.NominalRoot(new ProgramData { InstallLocation = T(@"C:\Users\u") }, _session));
        Assert.Null(_resolver.NominalRoot(new ProgramData { InstallLocation = T(@"%UNKNOWN%\x") }, _session));
    }

    [Fact]
    public void NominalRoot_TouchesNoFileSystem()
    {
        _resolver.NominalRoot(new ProgramData { InstallLocation = T(@"C:\Apps\Foo"), DisplayIcon = T(@"C:\Apps\Bar\b.exe,0") }, _session);

        Assert.Empty(_fs.Calls);
    }
}
