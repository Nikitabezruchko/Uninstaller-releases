using System.Runtime.InteropServices;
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

/// <summary>M-5 QA on the real file system, inside the S-17 sandbox only: P-44 (junction in slot, ReadOnly hard link, purge vs restore race).</summary>
public sealed partial class QaM5PurgeTests : SandboxTestBase
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Root => Path.Combine(Sandbox.Directory, "Q");

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLink(string link, string existing, IntPtr security);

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

    private static QuarantineItemHandle PutDirectory(QuarantineSession session, string source)
    {
        var handle = session.Plan(new(QuarantineItemKind.Directory, source, QuarantineSlotKind.Files, 1)).Item!;
        Directory.CreateDirectory(handle.SlotPath!);
        File.WriteAllText(Path.Combine(handle.SlotPath!, "inner.txt"), "i");
        Assert.Null(session.Complete(handle, QuarantineOutcome.Moved));
        return handle;
    }

    private static async Task<QuarantineItem> FirstItem(QuarantineStore fresh)
    {
        await fresh.ReconcileAsync();
        return (await fresh.EnumerateAsync(Ct)).Single().Parts.SelectMany(p => p.Items).First();
    }

    [Fact]
    public async Task JunctionInsideSlot_Purge_TargetNeverTouched()
    {
        var files = Files();
        var session = Open(Store(files));
        var handle = PutDirectory(session, Path.Combine(Sandbox.Directory, "app"));
        var outside = Path.Combine(Sandbox.Directory, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "victim.txt"), "keep");
        RawSetup.CreateJunction(Path.Combine(handle.SlotPath!, "junc"), outside);

        var fresh = Store(files);
        var item = await FirstItem(fresh);
        var result = await fresh.PurgeItemAsync(item, "age", Ct);

        TestContext.Current.SendDiagnosticMessage($"junction purge: {result.Status} {result.Detail}");
        Assert.Equal("keep", File.ReadAllText(Path.Combine(outside, "victim.txt")));
        Assert.True(result.Status is QuarantinePurgeStatus.Purged or QuarantinePurgeStatus.Corrupt or QuarantinePurgeStatus.Busy
            or QuarantinePurgeStatus.Failed or QuarantinePurgeStatus.Skipped, result.Status.ToString());
    }

    [Fact]
    public async Task ReadOnlyHardLinkInSlot_Purge_OutsideCopyKeepsContent()
    {
        var files = Files();
        var session = Open(Store(files));
        var handle = PutDirectory(session, Path.Combine(Sandbox.Directory, "app"));
        var outside = Path.Combine(Sandbox.Directory, "outside.txt");
        File.WriteAllText(outside, "precious");
        var link = Path.Combine(handle.SlotPath!, "hl.txt");
        Assert.True(CreateHardLink(link, outside, IntPtr.Zero), Marshal.GetLastWin32Error().ToString());
        File.SetAttributes(link, FileAttributes.ReadOnly);

        var fresh = Store(files);
        var item = await FirstItem(fresh);
        var result = await fresh.PurgeItemAsync(item, "age", Ct);

        // O-2 (P-44): a ReadOnly file with several hard links is never changed through our name, so the slot stays.
        Assert.Equal("precious", File.ReadAllText(outside));
        Assert.True((File.GetAttributes(outside) & FileAttributes.ReadOnly) != 0, "attribute of the outside name was changed");
        Assert.False(result.IsPurged, $"{result.Status} {result.Detail}");
        Assert.True(Directory.Exists(handle.SlotPath));
    }

    [Fact]
    public async Task ReadOnlyFileInSlot_Purge_SlotRemoved()
    {
        var files = Files();
        var session = Open(Store(files));
        var handle = Put(session, Path.Combine(Sandbox.Directory, "app", "a.txt"), "a");
        File.SetAttributes(handle.SlotPath!, FileAttributes.ReadOnly);

        var fresh = Store(files);
        var result = await fresh.PurgeItemAsync(await FirstItem(fresh), "age", Ct);

        Assert.True(result.IsPurged, $"{result.Status} {result.Detail}");
        Assert.False(File.Exists(handle.SlotPath));
    }

    [Fact]
    public async Task PurgeRacesRestore_ExactlyOneWins_NoPartialState()
    {
        var files = Files();
        var app = Path.Combine(Sandbox.Directory, "app");
        var session = Open(Store(files));
        for (var i = 0; i < 30; i++)
        {
            Put(session, Path.Combine(app, $"f{i}.txt"), "data" + i);
        }

        var store = Store(files);
        await store.ReconcileAsync();
        var items = (await store.EnumerateAsync(Ct)).Single().Parts.SelectMany(p => p.Items).ToList();
        using var executor = Executor(store);

        var restore = Task.Run(() => executor.RestoreAsync(new(session.OperationId), cancellationToken: Ct), Ct);
        var purges = items.Select(item => Task.Run(() => store.PurgeItemAsync(item, "age", Ct), Ct)).ToList();
        await Task.WhenAll(purges.Cast<Task>().Append(restore));

        var restored = (await restore).Items.Count(r => r.Outcome.Status == RestoreStatus.Restored);
        var purged = purges.Count(p => p.Result.IsPurged);
        TestContext.Current.SendDiagnosticMessage($"restored {restored}, purged {purged}");
        for (var i = 0; i < 30; i++)
        {
            var target = Path.Combine(app, $"f{i}.txt");
            if (File.Exists(target))
            {
                Assert.Equal("data" + i, File.ReadAllText(target));
            }
        }

        // an item cannot be both returned and purged
        var existing = Enumerable.Range(0, 30).Count(i => File.Exists(Path.Combine(app, $"f{i}.txt")));
        Assert.True(existing <= restored, $"{existing} files exist, restored={restored}");
        Assert.True(restored + purged <= 30, $"restored {restored} + purged {purged} > 30");
    }

    [Fact]
    public async Task PurgeTwiceConcurrently_SameItem_OnlyOnePurgedEntryNoException()
    {
        var files = Files();
        var session = Open(Store(files));
        var handle = Put(session, Path.Combine(Sandbox.Directory, "app", "a.txt"), "a");
        var fresh = Store(files);
        var item = await FirstItem(fresh);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => fresh.PurgeItemAsync(item, "age", Ct), Ct)));

        Assert.False(File.Exists(handle.SlotPath));
        Assert.Contains(results, r => r.IsPurged);
        var manifest = Directory.EnumerateFiles(Root, "manifest*", SearchOption.AllDirectories).First();
        var purgedLines = File.ReadAllLines(manifest).Count(l => l.Contains("\"Purged\"", StringComparison.Ordinal));
        Assert.True(purgedLines <= 1, $"Purged written {purgedLines} times");
    }
}
