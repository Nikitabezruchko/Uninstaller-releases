using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Icons;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Programs.Icons;

/// <summary>F-021 FR-1/FR-2, AC-1…AC-6. Fakes only (S-17).</summary>
public sealed class IconSourceResolverTests
{
    private readonly FakeSystem _system = FakeSystem.CreateDefault("u");
    private readonly RecordingFileSystem _fs;
    private readonly IconSourceResolver _resolver;

    public IconSourceResolverTests()
    {
        _fs = new RecordingFileSystem(_system.FileSystem);
        _resolver = new IconSourceResolver(new PathNormalizer(_system.Environment, _fs), _system.Environment, _fs);
    }

    private static RegText T(string value, bool expandable = false) => new(value, expandable);

    private IconSource? Resolve(string? icon = null, string? uninstall = null, string? location = null, string? logo = null) =>
        _resolver.Resolve(new ProgramData
        {
            DisplayIcon = icon is null ? null : T(icon),
            UninstallString = uninstall is null ? null : T(uninstall),
            InstallLocation = location is null ? null : T(location),
            LogoPath = logo,
            Version = "1.0",
        });

    [Fact]
    public void QuotedPathWithIndex_IsSplit() // AC-1
    {
        _system.FileSystem.AddFile(@"C:\Apps\Foo\foo.exe");

        var source = Resolve(icon: "\"C:\\Apps\\Foo\\foo.exe\",2");

        Assert.Equal(new IconKey(IconSourceKind.File, @"C:\Apps\Foo\foo.exe", 2), source!.Value.Key);
    }

    [Fact]
    public void NegativeIndex_IsKeptAsResourceId() // AC-2
    {
        _system.FileSystem.AddFile(@"C:\Apps\Foo\foo.exe");

        Assert.Equal(-101, Resolve(icon: @"C:\Apps\Foo\foo.exe,-101")!.Value.Key.Index);
    }

    [Fact]
    public void Msiexec_IsNeverASource() // AC-3
    {
        _system.FileSystem.AddFile(@"C:\Windows\System32\msiexec.exe");

        Assert.Null(Resolve(uninstall: "MsiExec.exe /X{11111111-2222-3333-4444-555555555555}", location: @"C:\Apps\Foo"));
        Assert.Null(Resolve(uninstall: @"C:\Windows\System32\msiexec.exe /X{1}", location: @"C:\Apps\Foo"));
    }

    [Fact]
    public void UninstallerInsideInstallLocation_IsASource_OutsideIsNot() // AC-4
    {
        _system.FileSystem.AddFile(@"C:\Apps\Foo\unins000.exe");
        _system.FileSystem.AddFile(@"C:\Other\unins000.exe");

        Assert.Equal(@"C:\Apps\Foo\unins000.exe", Resolve(uninstall: @"C:\Apps\Foo\unins000.exe", location: @"C:\Apps\Foo")!.Value.Key.Path);
        Assert.Null(Resolve(uninstall: @"C:\Other\unins000.exe", location: @"C:\Apps\Foo"));
        Assert.Null(Resolve(uninstall: @"C:\Apps\Foo\unins000.exe")); // no InstallLocation
    }

    [Fact]
    public void StoreLogo_IsTheFirstSource_WithTheVersion() // AC-5
    {
        _system.FileSystem.AddFile(@"C:\Program Files\WindowsApps\X_1.0\Assets\logo.png");
        _system.FileSystem.AddFile(@"C:\Apps\Foo\foo.exe");

        var source = Resolve(icon: @"C:\Apps\Foo\foo.exe", logo: @"C:\Program Files\WindowsApps\X_1.0\Assets\logo.png")!.Value;

        Assert.Equal(IconSourceKind.PackageLogo, source.Key.Kind);
        Assert.Equal("1.0", source.Version);
    }

    [Fact]
    public void NetworkMissingAndUnexpanded_AreRejected_WithoutNetworkAccess() // AC-6, S-19
    {
        _system.Environment.AddVolume(@"\\nas\apps\", VolumeKind.Network);

        Assert.Null(Resolve(icon: @"\\nas\apps\x.exe"));
        Assert.Null(Resolve(icon: @"C:\Gone\x.exe"));
        Assert.Null(Resolve(icon: "%UNKNOWN%\\x.exe"));
        Assert.Null(Resolve(icon: "\"%UNKNOWN%\\x.exe\",0"));
        Assert.False(_fs.Touched(@"\\"), "a network path must never reach the file system");
    }

    [Fact]
    public void ExpandableIcon_IsExpandedByTheEnvironment_AndFolderIsNotAFile()
    {
        _system.FileSystem.AddFile(@"C:\Windows\Installer\{G}\icon.ico");
        _system.FileSystem.AddDirectory(@"C:\Apps\Dir.exe");

        var source = Resolve(icon: @"%SystemRoot%\Installer\{G}\icon.ico,3");

        Assert.Equal(new IconKey(IconSourceKind.File, @"C:\Windows\Installer\{G}\icon.ico", 0), source!.Value.Key); // .ico: the index is meaningless
        Assert.Null(Resolve(icon: @"C:\Apps\Dir.exe"));
    }
}
