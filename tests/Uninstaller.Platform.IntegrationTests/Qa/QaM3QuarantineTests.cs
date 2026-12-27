using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Safety.Rules;
using Uninstaller.Core.Settings;
using Uninstaller.Platform.IntegrationTests.Sandbox;

namespace Uninstaller.Platform.IntegrationTests.Qa;

/// <summary>M-3 QA on the real file system, inside the S-17 sandbox only: P-13/safety-1 T-4, T-5; P-18/safety-1 T-4, T-5; safety-2 T-7.</summary>
public sealed class QaM3QuarantineTests : SandboxTestBase
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Root => Path.Combine(Sandbox.Directory, "Q");

    private IFileSystem Files()
    {
        IFileSystem files = Sandbox.FileSystem;
        if (!SandboxEnvironment.IsElevated)
        {
            Directory.CreateDirectory(Root);
            files = new SandboxedFileSystem(files, Sandbox) { SimulatedAdminRoot = Root };
        }

        return files;
    }

    private QuarantineStore Store(IFileSystem files)
    {
        var settings = Substitute.For<ISettingsStore>();
        settings.Current.Returns(new AppSettings { QuarantineFolder = Root });
        var journal = Substitute.For<IJournal>();
        journal.WriteAsync(Arg.Any<JournalEntry>(), Arg.Any<CancellationToken>()).Returns(JournalWriteResult.Success);
        var guard = new SafetyGuard(new PathNormalizer(Sandbox.Environment, files), Sandbox.Environment, files,
            Sandbox.Registry, settings, [new ForeignRootRule()], NullLogger<SafetyGuard>.Instance);
        return new QuarantineStore(files, Sandbox.Registry, Sandbox.Environment, settings, guard, journal, TimeProvider.System,
            [], NullLogger<QuarantineStore>.Instance, _ => Root);
    }

    private static RestoreExecutor Executor(QuarantineStore store)
    {
        var journal = Substitute.For<IJournal>();
        journal.WriteAsync(Arg.Any<JournalEntry>(), Arg.Any<CancellationToken>()).Returns(JournalWriteResult.Success);
        return new RestoreExecutor(store, [new FileRemovalHandler(), new RegistryRemovalHandler()], journal,
            (targets, _) => Task.FromResult<ForeignInstallIndex?>(new(targets, 1, [], PathTrie.Build([]), [])));
    }

    private static QuarantineSession Open(QuarantineStore store) =>
        store.OpenSession(new(new("App", null, null, "app"), false, QuarantineMode.Quarantine));

    private static QuarantineItemHandle Put(QuarantineSession session, string source, string content)
    {
        var handle = session.Plan(new(QuarantineItemKind.File, source, QuarantineSlotKind.Files, content.Length)).Item!;
        File.WriteAllText(handle.SlotPath!, content);
        Assert.Null(session.Complete(handle, QuarantineOutcome.Moved));
        return handle;
    }

    // ---- P-13 T-4 ----

    [Fact]
    public void T4_ParentOfTheQuarantineFolderIsAJunction_RefusedWithLinkInPath_NothingCreatedBehindIt()
    {
        var elsewhere = Path.Combine(Sandbox.Directory, "elsewhere");
        var link = Path.Combine(Sandbox.Directory, "link");
        Directory.CreateDirectory(elsewhere);
        RawSetup.CreateJunction(link, elsewhere);

        var error = Assert.Throws<SystemIoException>(() => Sandbox.FileSystem.CreateNewProtectedDirectory(Path.Combine(link, "Q"), grantUsersRead: false));

        Assert.Equal(IoErrorKind.LinkInPath, error.Kind);
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
    }

    // ---- P-13 T-5 ----

    [Fact]
    public async Task T5_TruncatedManifestOnDisk_IsReadReconciledAndIntactItemsRestore()
    {
        var files = Files();
        var app = Path.Combine(Sandbox.Directory, "app");
        var session = Open(Store(files));
        var first = Put(session, Path.Combine(app, "a.txt"), "a");
        var second = Put(session, Path.Combine(app, "b.txt"), "b");
        var manifest = Directory.EnumerateFiles(Root, "manifest.jsonl", SearchOption.AllDirectories).Single();
        var bytes = File.ReadAllBytes(manifest);
        File.WriteAllBytes(manifest, bytes[..^7]); // the outcome line of the second item is torn

        var store = Store(files);
        await store.ReconcileAsync();
        var items = (await store.EnumerateAsync(Ct)).Single().Parts.SelectMany(p => p.Items).ToList();
        using var executor = Executor(store);
        var result = await executor.RestoreAsync(new(session.OperationId), cancellationToken: Ct);

        Assert.Equal(2, items.Count);
        Assert.All(result.Items, r => Assert.True(r.Outcome.Status == RestoreStatus.Restored, r.ToString()));
        Assert.Equal("a", File.ReadAllText(Path.Combine(app, "a.txt")));
        Assert.Equal("b", File.ReadAllText(Path.Combine(app, "b.txt")));
        Assert.False(File.Exists(first.SlotPath));
        Assert.False(File.Exists(second.SlotPath));
    }

    // ---- P-18 T-4 ----

    [Fact]
    public void T4_DestinationAncestorReplacedByAJunction_MoveAndParentCreationRefused_NothingBehindTheLink()
    {
        var elsewhere = Path.Combine(Sandbox.Directory, "elsewhere");
        var link = Path.Combine(Sandbox.Directory, "app");
        var slot = Path.Combine(Sandbox.Directory, "slot.txt");
        Directory.CreateDirectory(elsewhere);
        File.WriteAllText(slot, "old");
        var identity = Sandbox.FileSystem.GetObjectIdentity(slot)!;
        RawSetup.CreateJunction(link, elsewhere);

        var move = Assert.Throws<SystemIoException>(() =>
            Sandbox.FileSystem.MoveFromQuarantine(slot, Path.Combine(link, "a.txt"), File.GetAttributes(slot), identity));
        var create = Assert.Throws<SystemIoException>(() => Sandbox.FileSystem.CreateRestoreDirectory(Path.Combine(link, "sub")));

        Assert.Equal(IoErrorKind.LinkInPath, move.Kind);
        Assert.Equal(IoErrorKind.LinkInPath, create.Kind);
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
        Assert.Equal("old", File.ReadAllText(slot));
    }

    // ---- P-18 T-5 / T-7 ----

    [Fact]
    public async Task T5_LongPathTrailingDotPercentAndTildeNames_AndAJunction_RestoreLiterally()
    {
        var files = Files();
        var app = Path.Combine(Sandbox.Directory, "app");
        var deep = Path.Combine(app, new string('d', 120), new string('e', 120), new string('f', 120), "file.txt");
        string[] names = [deep, Path.Combine(app, "name."), Path.Combine(app, "100% done.png"), Path.Combine(app, "x~1")];
        var session = Open(Store(files));
        foreach (var name in names)
        {
            Put(session, name, "old");
        }

        var target = Path.Combine(Sandbox.Directory, "target");
        Directory.CreateDirectory(target);
        var link = session.Plan(new(QuarantineItemKind.Link, Path.Combine(app, "link"), QuarantineSlotKind.Files, 0)).Item!;
        RawSetup.CreateJunction(link.SlotPath!, target);
        Assert.Null(session.Complete(link, QuarantineOutcome.Moved));

        using var executor = Executor(Store(files));
        var result = await executor.RestoreAsync(new(session.OperationId), cancellationToken: Ct);

        Assert.True(deep.Length > 400, deep.Length.ToString());
        Assert.All(result.Items, r => Assert.True(r.Outcome.Status == RestoreStatus.Restored, r.ToString()));
        foreach (var name in names)
        {
            Assert.Equal("old", File.ReadAllText(RawSetup.Extended(name)));
        }

        var stored = Directory.EnumerateFileSystemEntries(app).Select(Path.GetFileName).ToList();
        Assert.Contains("name.", stored);
        Assert.Contains("x~1", stored);
        var restored = new DirectoryInfo(Path.Combine(app, "link"));
        Assert.True(restored.Attributes.HasFlag(FileAttributes.ReparsePoint));
        Assert.Equal(target, restored.LinkTarget, ignoreCase: true);
        Assert.Empty(Directory.EnumerateFileSystemEntries(target));
    }

    [Fact]
    public async Task T7_DestinationThroughARealShortNameAlias_RejectedS19_NothingCreated()
    {
        var files = Files();
        var folder = Path.Combine(Sandbox.Directory, "Long Folder Name");
        Directory.CreateDirectory(folder);
        var alias = RawSetup.ShortName(folder);
        if (alias is null || !alias.Contains('~', StringComparison.Ordinal))
        {
            Assert.Skip("The temp volume has no 8.3 names.");
        }

        var aliasFolder = Path.Combine(Sandbox.Directory, Path.GetFileName(alias));
        var session = Open(Store(files));
        var handle = Put(session, Path.Combine(aliasFolder, "a.txt"), "old");

        using var executor = Executor(Store(files));
        var result = await executor.RestoreAsync(new(session.OperationId), cancellationToken: Ct);

        var outcome = Assert.Single(result.Items).Outcome;
        Assert.Equal(RestoreStatus.Rejected, outcome.Status);
        Assert.Equal(SafetyRuleId.S19, outcome.Rule);
        Assert.False(File.Exists(Path.Combine(folder, "a.txt")));
        Assert.True(File.Exists(handle.SlotPath));
    }
}
