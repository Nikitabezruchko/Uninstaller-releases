using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Launchers;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Tests.Programs;
using Uninstaller.Core.Programs.Games;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Qa;

/// <summary>M-6 QA: F-067 review R1-2 / R1-3 on fakes only (S-17).</summary>
public sealed class QaM6GameDetectionTests
{
    private const string Children = @"System\GameConfigStore\Children";
    private readonly FakeSystem _system = FakeSystem.CreateDefault("u");
    private readonly FakeProgramSource _source = new("registry");
    private readonly List<ProgramRecord> _records = [];

    private async Task<CatalogRig> LoadAsync(IRegistry registry)
    {
        _source.Records = _records;
        var normalizer = new PathNormalizer(_system.Environment, _system.FileSystem);
        var checker = new InstallPathChecker(normalizer, _system.Environment, _system.FileSystem, new ListLogger<InstallPathChecker>());
        var enricher = new GameDetectionEnricher(checker, normalizer, _system.Environment, _system.FileSystem, registry, new ListLogger<GameDetectionEnricher>());
        var rig = new CatalogRig([_source], [enricher], [new BuiltInProgramClassifier(), new LauncherClassifier(), new DetectionClassifier()], _system, _system.FileSystem);
        await rig.Catalog.LoadAsync(TestContext.Current.CancellationToken);
        return rig;
    }

    private void Add(string id, string location) =>
        _records.Add(CatalogRig.Rec(id, new ProgramData { DisplayName = id, InstallLocation = new RegText(location, false) }));

    private static ProgramTraits GameTrait(CatalogRig rig, string id) => rig.Program(id).Traits & ProgramTraits.Game;

    private void TwoPrograms()
    {
        // One = engine + platform SDK (A+C). Two = engine + GameConfigStore (A+D) via the "good" child.
        _system.FileSystem.AddFile(@"C:\G\One\UnityPlayer.dll").AddFile(@"C:\G\One\steam_api.dll")
            .AddDirectory(@"C:\G\Two\Engine\Binaries").AddFile(@"C:\G\Two\two.exe");
        Add("One", @"C:\G\One");
        Add("Two", @"C:\G\Two");
    }

    /// <summary>F-067 FR-7 / review R1-2: a non-IO exception (e.g. ArgumentException) from reading ONE child must not break group D for others.</summary>
    [Fact]
    [Trait("Bug", "BUG-M6-01")]
    public async Task R1_2_GetValueThrowsArgumentExceptionForOneChild_OthersStillClassified()
    {
        TwoPrograms();
        var registry = Substitute.For<IRegistry>();
        registry.GetSubKeyNames(RegistryHive.CurrentUser, RegistryView.Registry64, Children).Returns(["bad", "good"]);
        registry.GetValue(RegistryHive.CurrentUser, RegistryView.Registry64, Children + @"\bad", "MatchedExeFullPath")
            .Returns(_ => throw new ArgumentException("bad key name"));
        registry.GetValue(RegistryHive.CurrentUser, RegistryView.Registry64, Children + @"\good", "MatchedExeFullPath")
            .Returns(new RegistryStringValue(@"C:\G\Two\two.exe"));

        var rig = await LoadAsync(registry);

        Assert.Equal(ProgramTraits.Game, GameTrait(rig, "One"));
        Assert.Equal(ProgramTraits.Game, GameTrait(rig, "Two"));
    }

    [Fact]
    [Trait("Bug", "BUG-M6-01")]
    public async Task R1_2_GetSubKeyNamesThrowsArgumentException_GroupDIsOff_OthersClassified()
    {
        TwoPrograms();
        var registry = Substitute.For<IRegistry>();
        registry.GetSubKeyNames(RegistryHive.CurrentUser, RegistryView.Registry64, Children).Returns(_ => throw new ArgumentException("bad"));

        var rig = await LoadAsync(registry);

        Assert.Equal(ProgramTraits.Game, GameTrait(rig, "One"));
        Assert.Equal(ProgramTraits.None, GameTrait(rig, "Two"));
    }

    /// <summary>Same as above with the I/O exception the code does handle: the other child is still read.</summary>
    [Fact]
    public async Task R1_2_GetValueThrowsIoException_OtherChildIsStillRead()
    {
        TwoPrograms();
        var registry = Substitute.For<IRegistry>();
        registry.GetSubKeyNames(RegistryHive.CurrentUser, RegistryView.Registry64, Children).Returns(["bad", "good"]);
        registry.GetValue(RegistryHive.CurrentUser, RegistryView.Registry64, Children + @"\bad", "MatchedExeFullPath")
            .Returns(_ => throw new SystemIoException(IoErrorKind.AccessDenied, "denied"));
        registry.GetValue(RegistryHive.CurrentUser, RegistryView.Registry64, Children + @"\good", "MatchedExeFullPath")
            .Returns(new RegistryStringValue(@"C:\G\Two\two.exe"));

        var rig = await LoadAsync(registry);

        Assert.Equal(ProgramTraits.Game, GameTrait(rig, "Two"));
    }

    /// <summary>Review R1-3 (nit): InstallLocation that is itself a junction is not read through the enricher.</summary>
    [Fact]
    public async Task R1_3_InstallLocationIsAJunction_NotReadNotAGame()
    {
        _system.FileSystem.AddFile(@"C:\Real\UnityPlayer.dll").AddFile(@"C:\Real\steam_api.dll").AddJunction(@"C:\Games\Link", @"C:\Real");
        Add("Link", @"C:\Games\Link");

        var rig = await LoadAsync(_system.Registry);

        Assert.Equal(ProgramTraits.None, GameTrait(rig, "Link"));
    }
}
