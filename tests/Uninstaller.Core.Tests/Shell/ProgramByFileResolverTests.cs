using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Shell;
using Uninstaller.Core.Uninstall;
using Uninstaller.Core.Tests.Scanning;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Shell;

/// <summary>F-078 AC-4, AC-5: the owner of a file, over the real catalog and index on fakes (S-17).</summary>
public sealed class ProgramByFileResolverTests
{
    private const string Foo = @"C:\Program Files\Foo";
    private const string Bar = Foo + @"\addons\Bar";

    private readonly FakeSystem _system = FakeSystem.CreateDefault("alice");
    private readonly FakeProgramSource _source = new("registry");
    private readonly List<ProgramRecord> _records = [];

    private void Add(string name, string? location, Func<ProgramData, ProgramData>? configure = null)
    {
        var data = new ProgramData { DisplayName = name, KeyName = name, InstallLocation = location is null ? null : new RegText(location, false) };
        _records.Add(new ProgramRecord(new ProgramId(name), "registry", null, 0, configure?.Invoke(data) ?? data, []));
        _source.Records = [.. _records];
    }

    private Task<FileOwner> Resolve(string path)
    {
        var normalizer = new PathNormalizer(_system.Environment, _system.FileSystem);
        var settings = Substitute.For<ISettingsStore>();
        settings.Current.Returns(new AppSettings { QuarantineFolder = @"C:\$UninstallerQuarantine" });
        var checker = new InstallPathChecker(normalizer, _system.Environment, _system.FileSystem, new ListLogger<InstallPathChecker>());
        var catalog = new ProgramCatalog([_source], [], [new BuiltInProgramClassifier()], checker, TestClock.Create(), new ListLogger<ProgramCatalog>());
        var anchors = new AnchorService(normalizer, _system.Environment, _system.FileSystem, _system.Registry, new FakePackageManager(), settings, [],
            new ListLogger<AnchorService>());
        return new ProgramByFileResolver(new ProgramCatalogRefresh(catalog, new ListLogger<ProgramCatalogRefresh>()), anchors, normalizer, _system.Environment, _system.FileSystem, new ListLogger<ProgramByFileResolver>())
            .ResolveAsync(path, TestContext.Current.CancellationToken);
    }

    private void Files(params string[] paths)
    {
        foreach (var path in paths)
        {
            _system.FileSystem.AddFile(path, "x");
        }
    }

    [Fact]
    public async Task ExeShortcutAndNestedInstall_GiveTheDeepestOwner()
    {
        Add("Foo", Foo);
        Add("Bar", Bar);
        Files(Foo + @"\foo.exe", Bar + @"\bar.exe");
        _system.FileSystem.AddFile(@"C:\Links\foo.lnk", ShortcutBytes.Build(Foo + @"\foo.exe"));

        Assert.Equal("Foo", (await Resolve(Foo + @"\foo.exe")).Program?.DisplayName);
        Assert.Equal("Foo", (await Resolve(@"C:\Links\foo.lnk")).Program?.DisplayName);
        Assert.Equal("Bar", (await Resolve(Bar + @"\bar.exe")).Program?.DisplayName);
    }

    [Fact]
    public async Task Refusals_NoOwner_Protected_Conflict_SystemComponent_BrokenShortcut()
    {
        Add("Foo", Foo);
        Add("Twin A", @"C:\Program Files\Twin");
        Add("Twin B", @"C:\Program Files\Twin");
        Add("Driver", @"C:\Program Files\Driver", d => d with { SystemComponent = true });
        Files(@"C:\Loose\a.exe", @"C:\Windows\System32\notepad.exe", @"C:\Program Files\Twin\t.exe", @"C:\Program Files\Driver\d.exe");
        _system.FileSystem.AddFile(@"C:\Links\broken.lnk", ShortcutBytes.Build(@"C:\Gone\gone.exe"));

        Assert.Equal(FileOwnerRefusal.NotFound, (await Resolve(@"C:\Loose\a.exe")).Refusal);
        Assert.Equal(FileOwnerRefusal.ProtectedPath, (await Resolve(@"C:\Windows\System32\notepad.exe")).Refusal);
        Assert.Equal(FileOwnerRefusal.Ambiguous, (await Resolve(@"C:\Program Files\Twin\t.exe")).Refusal);
        Assert.Equal(FileOwnerRefusal.SystemComponent, (await Resolve(@"C:\Program Files\Driver\d.exe")).Refusal);
        Assert.Equal(FileOwnerRefusal.BrokenShortcut, (await Resolve(@"C:\Links\broken.lnk")).Refusal);
    }

    [Fact]
    public async Task F090_AC7_TheOwnExe_IsRefused()
    {
        const string exe = @"C:\Program Files\Uninstaller\Uninstaller.App.exe"; // ApplicationDirectory of the fake system
        Add("Foo", Foo);
        Files(exe);

        Assert.Equal(FileOwnerRefusal.ProtectedPath, (await Resolve(exe)).Refusal);
    }

    [Fact]
    public async Task LibraryRootsAndStoreRecords_OwnNothing()
    {
        Add("Library", @"D:\Library", d => d with { LauncherId = "steam", LauncherRole = LauncherRole.RootsHolder });
        Add("StoreApp", @"D:\StoreApp", d => d with { InstallerType = InstallerType.Store });
        _system.Environment.AddVolume(@"D:\", VolumeKind.Fixed);
        Files(@"D:\Library\x.exe", @"D:\StoreApp\y.exe");

        Assert.Equal(FileOwnerRefusal.NotFound, (await Resolve(@"D:\Library\x.exe")).Refusal);
        Assert.Equal(FileOwnerRefusal.NotFound, (await Resolve(@"D:\StoreApp\y.exe")).Refusal);
    }

    private static Func<ProgramData, ProgramData> With(string? icon = null, string? uninstall = null) => d => d with
    {
        DisplayIcon = icon is null ? null : new RegText(icon, false),
        UninstallString = uninstall is null ? null : new RegText(uninstall, false),
    };

    // safety-1 S1-1: folders of a foreign uninstaller or icon protect, but own nothing.
    [Theory]
    [InlineData(null, @"""C:\Program Files\Foo\bin\uninst.exe"" /product bar", "Foo", null)]
    [InlineData(@"C:\Program Files\Foo\bin\tool.exe,0", null, null, FileOwnerRefusal.Ambiguous)]
    [InlineData(@"C:\Program Files\Foo\bin\x.ico", null, "Foo", null)]
    public async Task S1_1_AnotherRecordPointingIntoTheFolder_DoesNotTakeTheFile(string? icon, string? uninstall, string? owner, FileOwnerRefusal? refusal)
    {
        Add("Foo", Foo);
        Add("Bar", @"C:\Bar", With(icon, uninstall));
        Files(Foo + @"\bin\tool.exe", Foo + @"\bin\uninst.exe", Foo + @"\bin\x.ico");

        var result = await Resolve(Foo + @"\bin\tool.exe");

        Assert.Equal((owner, refusal), (result.Program?.DisplayName, result.Refusal));
    }

    [Theory]
    [InlineData(@"C:\Program Files\Steam\steam.exe", @"""C:\Program Files\Steam\steam.exe"" steam://uninstall/480")]
    [InlineData(@"D:\Pb\chrome.exe", @"""D:\Pb\chrome.exe"" --uninstall-app-id=abc")]
    public async Task S1_1_TheHostOfARemovalCommand_BelongsToNobodyWithoutItsOwnRecord(string host, string command)
    {
        _system.Environment.AddVolume(@"D:\", VolumeKind.Fixed);
        Add("Game", null, With(icon: host, uninstall: command)); // even with the host as its icon
        Files(host);

        Assert.Equal(FileOwnerRefusal.NotFound, (await Resolve(host)).Refusal);
    }

    [Fact]
    public async Task S1_1_TheHostWithItsOwnRecord_IsTheOwner()
    {
        const string steam = @"C:\Program Files\Steam";
        const string browser = @"C:\Program Files\Browser";
        Add("Steam", steam, With(uninstall: $"\"{steam}\\uninstall.exe\""));
        Add("Game", null, With(uninstall: $"\"{steam}\\steam.exe\" steam://uninstall/480"));
        Add("Browser", browser);
        Add("Web app", null, With(uninstall: $"\"{browser}\\chrome.exe\" --uninstall-app-id=abc"));
        Files(steam + @"\steam.exe", steam + @"\uninstall.exe", browser + @"\chrome.exe");

        Assert.Equal("Steam", (await Resolve(steam + @"\steam.exe")).Program?.DisplayName);
        Assert.Equal("Browser", (await Resolve(browser + @"\chrome.exe")).Program?.DisplayName);
    }

    [Fact]
    public async Task WithoutInstallLocation_OnlyTheExactExeCounts_AndTwoAreAmbiguous()
    {
        Add("Solo", null, With(icon: @"C:\Solo\solo.exe"));
        Add("One", null, With(icon: @"C:\Shared\app.exe"));
        Add("Two", null, With(icon: @"C:\Shared\app.exe"));
        Files(@"C:\Solo\solo.exe", @"C:\Solo\other.exe", @"C:\Shared\app.exe");

        Assert.Equal("Solo", (await Resolve(@"C:\Solo\solo.exe")).Program?.DisplayName);
        Assert.Equal(FileOwnerRefusal.NotFound, (await Resolve(@"C:\Solo\other.exe")).Refusal);
        Assert.Equal(FileOwnerRefusal.Ambiguous, (await Resolve(@"C:\Shared\app.exe")).Refusal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IncompleteCatalog_PartialSourceOrUncheckedMsi_IsListUnavailable(bool partial)
    {
        Add("Foo", Foo);
        Add("Bar", Bar, partial ? null : d => d with { InstallerType = InstallerType.Msi, MsiState = MsiRegistration.NotChecked });
        if (partial)
        {
            _source.Status = new SourceStatus(SourceState.Partial, "one key");
        }

        Files(Bar + @"\bar.exe");

        Assert.Equal(FileOwnerRefusal.ListUnavailable, (await Resolve(Bar + @"\bar.exe")).Refusal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // only the icon of the other program points into the package folder
    public async Task AStorePackageOnTheFolder_WithAnotherOwner_IsAmbiguous(bool sameInstallLocation)
    {
        _system.Environment.AddVolume(@"D:\", VolumeKind.Fixed);
        Add("StoreApp", @"D:\StoreApp", d => d with { InstallerType = InstallerType.Store });
        Add("Other", sameInstallLocation ? @"D:\StoreApp" : null, sameInstallLocation ? null : With(icon: @"D:\StoreApp\y.exe"));
        Files(@"D:\StoreApp\y.exe");

        Assert.Equal(FileOwnerRefusal.Ambiguous, (await Resolve(@"D:\StoreApp\y.exe")).Refusal);
    }

    [Fact]
    public async Task FailedSource_IsListUnavailable()
    {
        Add("Foo", Foo);
        Files(Foo + @"\foo.exe");
        _source.Failure = new InvalidOperationException("boom");

        Assert.Equal(FileOwnerRefusal.ListUnavailable, (await Resolve(Foo + @"\foo.exe")).Refusal);
    }
}
