using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Msi;
using Uninstaller.Core.Programs.Size;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Programs;

/// <summary>F-026 AC-4, AC-5, AC-12 and ADR-013 p.4/p.5: partial runs, the enrichers' scope, no snapshot without a change.</summary>
public sealed class PartialRefreshTests
{
    private const string CodeA = "{A0000000-0000-0000-0000-00000000000A}";
    private const string CodeB = "{B0000000-0000-0000-0000-00000000000B}";
    private const string CodeStore = "{C0000000-0000-0000-0000-00000000000C}";

    private readonly FakeProgramSource _registry = new("registry");
    private readonly FakeProgramSource _store = new("store");
    private readonly FakeMsiInstaller _msi = new();

    private static ProgramData Msi(string name, string code) => new() { DisplayName = name, ProductCode = code, InstallerType = InstallerType.Msi };

    private sealed class Recording : IProgramEnricher
    {
        public string Id => "rec";

        public List<IReadOnlySet<string>?> Scopes { get; } = [];

        public List<string[]> Seen { get; } = [];

        public Task EnrichAsync(CatalogSnapshot current, IPatchSink sink, CancellationToken ct)
        {
            Scopes.Add(sink.Scope);
            Seen.Add([.. current.Programs.Select(p => p.Id.Value).Where(id => sink.Scope is null || sink.Scope.Contains(id))]);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task PartialRun_HandsEnrichersTheScopeOfTheRefreshedSourceOnly_AC4()
    {
        _registry.Records = [CatalogRig.Rec("reg:A", new ProgramData { DisplayName = "A" })];
        _store.Records = [CatalogRig.Rec("store:S", new ProgramData { DisplayName = "S" }, source: "store")];
        var enricher = new Recording();
        var rig = new CatalogRig([_registry, _store], [enricher]);
        await rig.Catalog.LoadAsync(CancellationToken.None);

        _registry.Records = [.. _registry.Records, CatalogRig.Rec("reg:N", new ProgramData { DisplayName = "N" })];
        await rig.Catalog.RefreshAsync(new HashSet<string> { "registry" }, CancellationToken.None);

        Assert.Null(enricher.Scopes[0]);
        Assert.Equal(["reg:A", "reg:N"], enricher.Scopes[1]!.Order());
        Assert.Equal(1, _store.ReadCount); // the other source was not read again
    }

    [Fact]
    public async Task MsiEnricher_InAPartialRun_AsksOnlyAboutTheNewProgram_AndKeepsTheOthersPatches_AC4()
    {
        _registry.Records = [CatalogRig.Rec("reg:A", Msi("A", CodeA))];
        _msi.Add(CodeA, MsiContext.Machine, new MsiProductInfo(@"C:\A", null, "PubA", "1"));
        _msi.Add(CodeB, MsiContext.Machine, new MsiProductInfo(@"C:\B", null, "PubB", "2"));
        _msi.Add(CodeStore, MsiContext.Machine, new MsiProductInfo(@"C:\S", null, "PubS", "3"));
        _store.Records = [CatalogRig.Rec("store:S", Msi("S", CodeStore), source: "store")];
        var rig = new CatalogRig([_registry, _store], [new MsiEnricher(_msi, new ListLogger<MsiEnricher>())]);
        await rig.Catalog.LoadAsync(CancellationToken.None);
        var before = _msi.Queries.Count;

        _registry.Records = [.. _registry.Records, CatalogRig.Rec("reg:B", Msi("B", CodeB))];
        await rig.Catalog.RefreshAsync(new HashSet<string> { "registry" }, CancellationToken.None);

        var asked = _msi.Queries.Skip(before).Select(q => q.Code).ToArray();
        Assert.Contains(CodeB, asked); // the new program
        Assert.DoesNotContain(CodeStore, asked); // the other source is not asked again
        Assert.Equal(MsiRegistration.Registered, rig.Program("reg:A").Data.MsiState); // its patch from the earlier run was not dropped
        Assert.Equal(MsiRegistration.Registered, rig.Program("reg:B").Data.MsiState);
        Assert.NotEqual(MsiRegistration.NotChecked, rig.Program("store:S").Data.MsiState); // a patch of the untouched source survived
    }

    [Fact]
    public async Task SizeEnricher_InAPartialRun_DoesNotMeasureOtherSourcesAgain_AC4()
    {
        var system = FakeSystem.CreateDefault("u");
        system.FileSystem.AddDirectory(@"C:\Apps\A").AddSizedFile(@"C:\Apps\A\a.bin", 1000)
            .AddDirectory(@"C:\Apps\B").AddSizedFile(@"C:\Apps\B\b.bin", 2000)
            .AddDirectory(@"C:\Apps\S").AddSizedFile(@"C:\Apps\S\s.bin", 3000);
        var recording = new RecordingFileSystem(system.FileSystem);
        var normalizer = new PathNormalizer(system.Environment, recording);
        var checker = new InstallPathChecker(normalizer, system.Environment, recording, new ListLogger<InstallPathChecker>());
        var size = new ProgramSizeEnricher(
            checker, new SizeFolderResolver(normalizer, system.Environment, recording), new FolderSizeCalculator(recording, new ListLogger<FolderSizeCalculator>()),
            TestClock.Create(), new ListLogger<ProgramSizeEnricher>(), TimeSpan.FromMilliseconds(5));
        ProgramData At(string name, string folder) => new() { DisplayName = name, InstallLocation = new RegText(folder, false) };
        _registry.Records = [CatalogRig.Rec("reg:A", At("A", @"C:\Apps\A"))];
        _store.Records = [CatalogRig.Rec("store:S", At("S", @"C:\Apps\S"), source: "store")];
        var rig = new CatalogRig([_registry, _store], [size], system: system, fileSystem: recording);
        await rig.Catalog.LoadAsync(CancellationToken.None);
        await CatalogRig.WaitForAsync(() => rig.Program("reg:A").Data.SizeBytes == 1000 && rig.Program("store:S").Data.SizeBytes == 3000);
        int StoreWalks() => recording.Calls.Count(c => c.Operation.StartsWith("Enumerate", StringComparison.Ordinal) && c.Path.StartsWith(@"C:\Apps\S", StringComparison.OrdinalIgnoreCase));
        var storeBefore = StoreWalks();
        Assert.True(storeBefore > 0); // the first run did measure it

        _registry.Records = [.. _registry.Records, CatalogRig.Rec("reg:B", At("B", @"C:\Apps\B"))];
        await rig.Catalog.RefreshAsync(new HashSet<string> { "registry" }, CancellationToken.None);
        await CatalogRig.WaitForAsync(() => rig.Program("reg:B").Data.SizeBytes == 2000);

        Assert.Equal(storeBefore, StoreWalks()); // the folder of the other source is not walked again
        Assert.Equal(3000, rig.Program("store:S").Data.SizeBytes); // not dropped at the end of the partial run
        Assert.Equal(1000, rig.Program("reg:A").Data.SizeBytes);
    }

    [Fact]
    public async Task UnchangedData_PublishesNoSnapshotAndNoEvent_AC5()
    {
        _registry.Records = [CatalogRig.Rec("reg:A", new ProgramData { DisplayName = "A" })];
        var rig = new CatalogRig([_registry]);
        await rig.Catalog.LoadAsync(CancellationToken.None);
        var version = rig.Catalog.Current.Version;
        var events = rig.Events.Count;

        await rig.Catalog.RefreshAsync(new HashSet<string> { "registry" }, CancellationToken.None);

        Assert.Equal(version, rig.Catalog.Current.Version);
        Assert.Equal(events, rig.Events.Count);
    }

    [Fact]
    public async Task AFailingSourceChangesTheStatus_SoItIsPublished_AC12()
    {
        _registry.Records = [CatalogRig.Rec("reg:A", new ProgramData { DisplayName = "A" })];
        var rig = new CatalogRig([_registry]);
        await rig.Catalog.LoadAsync(CancellationToken.None);
        var version = rig.Catalog.Current.Version;

        _registry.Failure = new InvalidOperationException("boom");
        await rig.Catalog.RefreshAsync(new HashSet<string> { "registry" }, CancellationToken.None);

        Assert.Equal(version + 1, rig.Catalog.Current.Version);
        Assert.Equal(SourceState.Failed, rig.Catalog.Current.Sources["registry"].State);
        Assert.NotNull(rig.Catalog.Current.Find(new ProgramId("reg:A")));
    }

    [Fact]
    public async Task SourcesReadCallback_RunsAfterTheSources_BeforeTheEnrichers()
    {
        _registry.Records = [CatalogRig.Rec("reg:A", new ProgramData { DisplayName = "A" })];
        var order = new List<string>();
        var rig = new CatalogRig([_registry], [new Ordered(order)]);

        await rig.Catalog.RefreshAsync(null, CancellationToken.None, () => order.Add($"read:{rig.Catalog.Current.Programs.Length}"));

        Assert.Equal(["read:1", "enrich"], order);
    }

    private sealed class Ordered(List<string> order) : IProgramEnricher
    {
        public string Id => "ordered";

        public Task EnrichAsync(CatalogSnapshot current, IPatchSink sink, CancellationToken ct)
        {
            order.Add("enrich");
            return Task.CompletedTask;
        }
    }
}
