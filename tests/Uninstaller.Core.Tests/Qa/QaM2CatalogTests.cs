using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Msi;
using Uninstaller.Core.Programs.Registry;
using Uninstaller.Core.Programs.Size;
using Uninstaller.Core.Programs.Inspect;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Qa;

/// <summary>M-2 tester: safety tests T-* of P-07/P-08/P-10 and cross-package catalog behaviour. Fakes only (S-17).</summary>
public sealed class QaM2CatalogTests
{
    private const string A = "{A1B2C3D4-0000-1111-2222-333344445555}";
    private readonly FakeSystem _system = FakeSystem.CreateDefault("u");
    private readonly FakeRegistry _registry = new();

    private ProgramCatalog Catalog(IEnumerable<IProgramEnricher>? enrichers = null, params IProgramSource[] sources)
    {
        var checker = new InstallPathChecker(
            new PathNormalizer(_system.Environment, _system.FileSystem), _system.Environment, _system.FileSystem, new ListLogger<InstallPathChecker>());
        return new ProgramCatalog(sources, enrichers ?? [], [new BuiltInProgramClassifier()], checker, TestClock.Create(), new ListLogger<ProgramCatalog>());
    }

    private RegistryProgramSource RegSource() =>
        new(new RegistryUninstallReader(_registry, TestClock.Create(), new ListLogger<RegistryUninstallReader>()));

    private sealed class PatchEnricher(string id, params ProgramPatch[] patches) : IProgramEnricher
    {
        public string Id => id;

        public Task EnrichAsync(CatalogSnapshot current, IPatchSink sink, CancellationToken ct)
        {
            sink.Submit(patches);
            return Task.CompletedTask;
        }
    }

    // P-08 T-1
    [Fact]
    public async Task T1_PatchReplacingInstallLocation_IsRecorded()
    {
        UninstallKeyBuilder.Machine64(_registry, "Foo").Program("Foo", null).Text("InstallLocation", @"C:\Apps\Foo");
        _system.FileSystem.AddDirectory(@"C:\Apps\Foo");
        var src = RegSource();
        var id = (await src.ReadAsync(CancellationToken.None)).Records.Single().Id;
        var enr = new PatchEnricher("e", new ProgramPatch(id, d => d with { InstallLocation = new RegText(@"C:\Windows\System32", false) }));
        var catalog = Catalog([enr], src);

        await catalog.LoadAsync(CancellationToken.None);

        var program = catalog.Current.Programs.Single();
        // Documented behaviour: a patch may replace InstallLocation; protected paths are then rejected by the path checker.
        Assert.NotEqual(InstallPathState.Present, program.PathState);
    }

    // P-08 T-1 (rename from the S-15 pattern)
    [Trait("Bug", "BUG-M2-01")]
    [Fact]
    public async Task T1_RenameAwayFromSystemPattern_KeepsNoLeftoverSearch()
    {
        UninstallKeyBuilder.Machine64(_registry, "Dotnet").Program("Microsoft .NET SDK 8.0.100 (x64)", null);
        var src = RegSource();
        var id = (await src.ReadAsync(CancellationToken.None)).Records.Single().Id;
        var enr = new PatchEnricher("e", new ProgramPatch(id, d => d with { DisplayName = "Harmless Tool" }));
        var catalog = Catalog([enr], src);

        await catalog.LoadAsync(CancellationToken.None);

        Assert.True(catalog.Current.Programs.Single().Traits.HasFlag(ProgramTraits.NoLeftoverSearch), "renamed S-15 program lost NoLeftoverSearch");
    }

    // P-08 T-2: decision recorded
    [Fact]
    public void T2_MsiExecFromForeignFolder_IsRecognizedByFileName()
    {
        var data = new ProgramData { UninstallString = new RegText(@"""C:\Other\msiexec.exe"" /x" + A, false) };

        Assert.Equal(A, MsiProductCodeRecognizer.Recognize("Foo", data));
    }

    // P-08 T-3
    [Fact]
    public async Task T3_GuidKeyAndWrapperKey_AreOneProgram_BothKeysLinked()
    {
        UninstallKeyBuilder.Machine64(_registry, A).Program("Foo", null).Number("WindowsInstaller", 1);
        UninstallKeyBuilder.Machine64(_registry, "FooSuite").Program("Foo Suite", "msiexec /x" + A).Number("SystemComponent", 1);
        var catalog = Catalog(null, RegSource());

        await catalog.LoadAsync(CancellationToken.None);

        var program = catalog.Current.Programs.Single();
        Assert.Equal(2, program.LinkedKeys.Length);
        Assert.True(program.Traits.HasFlag(ProgramTraits.NoLeftoverSearch));
    }

    // P-08 T-4
    [Fact]
    public void T4_SizeFolder_CommonFilesAllowed_DownloadsRejected()
    {
        _system.FileSystem.AddDirectory(@"C:\Program Files\Common Files\Vendor");
        var normalizer = new PathNormalizer(_system.Environment, _system.FileSystem);
        var resolver = new SizeFolderResolver(normalizer, _system.Environment, _system.FileSystem);
        var session = new InstallPathChecker(normalizer, _system.Environment, _system.FileSystem, new ListLogger<InstallPathChecker>()).CreateSession();

        var icon = resolver.Resolve(new ProgramData { DisplayIcon = new RegText(@"C:\Program Files\Common Files\Vendor\x.exe", false) }, session);
        Assert.Equal(@"C:\Program Files\Common Files\Vendor", icon?.Value);

        _system.FileSystem.AddDirectory(@"C:\Users\u\Downloads");
        var dl = resolver.Resolve(new ProgramData { UninstallString = new RegText(@"C:\Users\u\Downloads\setup.exe", false) }, session);
        Assert.Null(dl);
    }

    // P-07 T-6 / P-08 R1-4 style: unknown protected folders never make Broken
    [Fact]
    public async Task EmptyRegistry_GivesEmptyCatalog_NoCrash()
    {
        var catalog = Catalog(null, RegSource());

        await catalog.LoadAsync(CancellationToken.None);

        Assert.Empty(catalog.Current.Programs);
    }

    // Broken values in registry
    [Fact]
    public async Task BrokenValues_DoNotCrashAndNoNameEntriesAreSkipped()
    {
        UninstallKeyBuilder.Machine64(_registry, "NoName").Text("UninstallString", "x");
        UninstallKeyBuilder.Machine64(_registry, "BadTypes").Number("DisplayName", 5).Text("InstallLocation", new string('x', 40000));
        UninstallKeyBuilder.Machine64(_registry, "Uni").Program("Программа \u202E 日本語 " + new string('я', 3000), @"C:\Путь\unins.exe");
        var catalog = Catalog(null, RegSource());

        await catalog.LoadAsync(CancellationToken.None);

        Assert.Contains(catalog.Current.Programs, p => p.DisplayName.StartsWith("Программа", StringComparison.Ordinal));
        Assert.DoesNotContain(catalog.Current.Programs, p => string.IsNullOrWhiteSpace(p.DisplayName));
    }

    // P-10 T-4
    [Theory]
    [InlineData("HTTP://example.com/")]
    [InlineData(@"https:\\host")]
    [InlineData(@"\\server\share")]
    [InlineData("file://host/x")]
    [InlineData("shell:startup")]
    [InlineData("ms-settings:privacy")]
    [InlineData("%68ttp://example.com")]
    [InlineData("https://exämple.com\u202E")]
    [InlineData("http://")]
    [InlineData("https://127.0.0.1:99999")]
    public void T4_PublisherUrl_OnlyWebAddresses(string value)
    {
        var uri = PublisherUrl.Validate(value);

        if (uri is not null)
        {
            Assert.True(uri.Scheme is "http" or "https");
            Assert.Empty(uri.UserInfo);
            Assert.NotEmpty(uri.Host);
            Assert.DoesNotContain('\u202E', uri.AbsoluteUri);
        }
    }

    [Fact]
    public void T4_PublisherUrl_UppercaseHttp_IsAccepted_AsHttp()
    {
        Assert.Equal("http://example.com/", PublisherUrl.Validate("HTTP://example.com/")?.AbsoluteUri);
    }
}
