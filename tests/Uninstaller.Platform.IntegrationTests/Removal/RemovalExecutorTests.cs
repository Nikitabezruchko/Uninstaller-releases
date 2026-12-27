using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Safety.Rules;
using Uninstaller.Core.Settings;
using Uninstaller.Platform.IntegrationTests.Sandbox;

namespace Uninstaller.Platform.IntegrationTests.Removal;

public sealed class RemovalExecutorTests : SandboxTestBase
{
    [Fact]
    public async Task IsolatedFolderWithJunctionAndHkcuKey_AreRecoverable()
    {
        var root = Path.Combine(Sandbox.Directory, "Q");
        var app = Path.Combine(Sandbox.Directory, "App");
        var neighbor = Path.Combine(Sandbox.Directory, "Other");
        Directory.CreateDirectory(app);
        Directory.CreateDirectory(neighbor);
        File.WriteAllText(Path.Combine(app, "file"), "data");
        File.WriteAllText(Path.Combine(neighbor, "keep"), "original");
        RawSetup.CreateJunction(Path.Combine(app, "link"), neighbor);
        var key = Sandbox.RegistryRoot + @"\App";
        var registry = Sandbox.Registry;
        registry.CreateKey(RegistryHive.CurrentUser, RegistryView.Registry64, key);
        var files = Sandbox.FileSystem;
        if (!SandboxEnvironment.IsElevated)
        {
            Directory.CreateDirectory(root);
            files = new SandboxedFileSystem(files, Sandbox) { SimulatedAdminRoot = root };
        }

        var settings = Substitute.For<ISettingsStore>();
        settings.Current.Returns(new AppSettings { QuarantineFolder = root });
        var journal = Substitute.For<IJournal>();
        journal.WriteAsync(Arg.Any<JournalEntry>(), Arg.Any<CancellationToken>()).Returns(JournalWriteResult.Success);
        var normalizer = new PathNormalizer(Sandbox.Environment, files);
        var guard = new SafetyGuard(normalizer, Sandbox.Environment, files, registry, settings,
            [new ForeignRootRule()], NullLogger<SafetyGuard>.Instance);
        var store = new QuarantineStore(files, registry, Sandbox.Environment, settings, guard, journal, TimeProvider.System,
            [], NullLogger<QuarantineStore>.Instance, _ => root);
        var targets = new RemovalTargets(new ProgramId("App"), []);
        var index = new ForeignInstallIndex(targets, 1, [], PathTrie.Build([]), []);
        var evidence = new Evidence(EvidenceKind.PathInsideInstallRoot, Confidence.High, targets.Primary.Program,
            app, [new(EvidenceDataKeys.Root, app)], coversContents: true);
        Finding Whole(FindingTarget target) => Finding.Create(new Candidate(target, FindingGroup.Files, [evidence]), targets.Primary, targets)
            .WithContents(ContentPlan.Create(ContentMode.Whole, [], [], true));
        var folder = Whole(new FileSystemTarget(normalizer.Normalize(app, PathInputKind.Literal).Value!, true));
        var reg = Whole(new RegistryKeyTarget(normalizer.NormalizeRegistryKey(
            RegistryHive.CurrentUser, RegistryView.Registry64, key, PathInputKind.Literal).Value!));
        var executor = new RemovalExecutor(files, registry, Sandbox.Environment, normalizer, guard, store, journal,
            [new RegistryRemovalHandler(), new FileRemovalHandler()], NullLogger<RemovalExecutor>.Instance);
        var result = await executor.ExecuteAsync(new(targets, [folder, reg]), index, cancellationToken: TestContext.Current.CancellationToken);

        Assert.All(result.Items, i => Assert.True(i.Status == RemovalStatus.Quarantined, i.ToString()));
        Assert.False(Directory.Exists(app));
        Assert.False(registry.KeyExists(RegistryHive.CurrentUser, RegistryView.Registry64, key));
        Assert.Equal("original", File.ReadAllText(Path.Combine(neighbor, "keep")));
        var operation = Assert.Single(Directory.GetDirectories(root));
        var slot = Assert.Single(Directory.GetDirectories(Path.Combine(operation, "files")));
        Assert.Equal("data", File.ReadAllText(Path.Combine(slot, "file")));
        Assert.True(files.GetQuarantineSource(Path.Combine(slot, "link"))!.IsReparsePoint);
        var copy = Assert.Single(Directory.GetFiles(Path.Combine(operation, "registry"), "*.reg"));
        Assert.Equal(key, RegFileReader.TryRead(files.ReadAllBytes(copy), out _)!.RootPhysicalSubKey);
    }
}
