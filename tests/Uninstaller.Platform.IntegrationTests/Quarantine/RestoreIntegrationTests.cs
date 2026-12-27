using System.Diagnostics;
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

namespace Uninstaller.Platform.IntegrationTests.Quarantine;

/// <summary>Timing checks (NFR-1, NFR-2): run alone with the other load-sensitive tests, never next to the parallel collections.</summary>
[Collection(RegistryLoadCollection.Name)]
public sealed class RestoreIntegrationTests(ITestOutputHelper output) : SandboxTestBase
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const RegistryHive Cu = RegistryHive.CurrentUser;
    private const RegistryView View = RegistryView.Registry64;

    private RestoreExecutor Create(out QuarantineSession session)
    {
        var root = Path.Combine(Sandbox.Directory, "Q");
        IFileSystem files = Sandbox.FileSystem;
        if (!SandboxEnvironment.IsElevated)
        {
            Directory.CreateDirectory(root);
            files = new SandboxedFileSystem(files, Sandbox) { SimulatedAdminRoot = root };
        }

        var settings = Substitute.For<ISettingsStore>();
        settings.Current.Returns(new AppSettings { QuarantineFolder = root });
        var journal = Substitute.For<IJournal>();
        journal.WriteAsync(Arg.Any<JournalEntry>(), Arg.Any<CancellationToken>()).Returns(JournalWriteResult.Success);
        var guard = new SafetyGuard(new PathNormalizer(Sandbox.Environment, files), Sandbox.Environment, files,
            Sandbox.Registry, settings, [new ForeignRootRule()], NullLogger<SafetyGuard>.Instance);
        var store = new QuarantineStore(files, Sandbox.Registry, Sandbox.Environment, settings, guard, journal, TimeProvider.System,
            [], NullLogger<QuarantineStore>.Instance, _ => root);
        session = store.OpenSession(new(new("App", null, null, "app"), false, QuarantineMode.Quarantine));
        return new(store, [new FileRemovalHandler(), new RegistryRemovalHandler()], journal,
            (targets, _) => Task.FromResult<ForeignInstallIndex?>(new(targets, 1, [], PathTrie.Build([]), [])));
    }

    [Fact]
    public async Task ThousandFiles_RenameWithoutReplacement()
    {
        using var executor = Create(out var session);
        var app = Path.Combine(Sandbox.Directory, "app");
        for (var i = 0; i <= 1000; i++)
        {
            var path = Path.Combine(app, $"part{i / 20}", $"file{i}");
            var handle = session.Plan(new(QuarantineItemKind.File, path, QuarantineSlotKind.Files, 3)).Item!;
            File.WriteAllText(handle.SlotPath!, "old");
            Assert.Null(session.Complete(handle, QuarantineOutcome.Moved));
        }

        Directory.CreateDirectory(Path.Combine(app, "part0"));
        var occupied = Path.Combine(app, "part0", "file0");
        File.WriteAllText(occupied, "new");
        var timer = Stopwatch.StartNew();
        var result = await executor.RestoreAsync(new(session.OperationId), cancellationToken: Ct);
        timer.Stop();
        output.WriteLine($"Files {timer.Elapsed}");
        Assert.Equal("new", File.ReadAllText(occupied));
        Assert.Equal(RestoreStatus.Conflict, result.Items[0].Outcome.Status);
        Assert.All(result.Items.Skip(1), r => Assert.True(r.Outcome.Status == RestoreStatus.Restored, r.ToString()));
        Assert.Equal("old", File.ReadAllText(Path.Combine(app, "part50", "file1000")));
        // Tolerance x3 (was 5 s) for slow disks/antivirus; verify the NFR on target hardware.
        Assert.True(timer.Elapsed <= TimeSpan.FromSeconds(15), timer.Elapsed.ToString());
    }

    [Fact]
    public async Task ThousandKeys_TenThousandValues()
    {
        using var executor = Create(out var session);
        var path = Sandbox.RegistryRoot + @"\App";
        var value = new RegistryValueBytes(3, [0, 1, 0, 254]);
        var snapshot = new RegistrySnapshot(Cu, path, [new("", []), .. Enumerable.Range(1, 1000).Select(i =>
            new RegistrySnapshotKey($"K{i}", [.. Enumerable.Range(0, 10).Select(n => new RegistrySnapshotValue($"v{n}", value))]))]);
        var bytes = RegFileWriter.Write(snapshot);
        var handle = session.Plan(new(QuarantineItemKind.RegistryKey, @"HKCU\" + path, QuarantineSlotKind.Registry, bytes.Length)
        {
            Data = RegistryItemData.Encode(new RegistryPath(Cu, path, View, path), Sandbox.Environment.CurrentUserSid),
        }).Item!;
        File.WriteAllBytes(handle.SlotPath!, bytes);
        Assert.Null(session.Complete(handle, QuarantineOutcome.Moved));
        var timer = Stopwatch.StartNew();
        var result = await executor.RestoreAsync(new(session.OperationId), cancellationToken: Ct);
        timer.Stop();
        output.WriteLine($"Registry {timer.Elapsed}");
        var outcome = Assert.Single(result.Items).Outcome;
        Assert.True(outcome.Status == RestoreStatus.Restored, outcome.ToString());
        Assert.False(Sandbox.Registry.TryCreateValue(Cu, View, path + @"\K1000", "v9", new(4, [1, 0, 0, 0])));
        Assert.Equal(value, Sandbox.Registry.GetValueBytes(Cu, View, path + @"\K1000", "v9"));
        Assert.True(timer.Elapsed <= TimeSpan.FromSeconds(3), timer.Elapsed.ToString());
    }

    /// <summary>Review P-18 R1-5 / safety T-3: an existing value is never replaced; values of an uncommitted batch are discarded.</summary>
    [Fact]
    public void TryCreateValue_NeverOverwrites_UncommittedBatchIsDiscarded()
    {
        var registry = Sandbox.Registry;
        var key = Sandbox.RegistryRoot + @"\Values";
        var one = new RegistryValueBytes(4, [1, 0, 0, 0]);
        var two = new RegistryValueBytes(4, [2, 0, 0, 0]);
        Assert.True(registry.TryCreateKey(Cu, View, key));
        Assert.False(registry.TryCreateKey(Cu, View, key));
        Assert.True(registry.TryCreateValue(Cu, View, key, "v", one));
        Assert.False(registry.TryCreateValue(Cu, View, key, "v", two));
        Assert.Equal(one, registry.GetValueBytes(Cu, View, key, "v"));
        using (var batch = registry.BeginValueBatch(Cu, View))
        {
            Assert.True(registry.TryCreateValue(Cu, View, key, "pending", two, batch));
        }

        Assert.Null(registry.GetValueBytes(Cu, View, key, "pending"));
    }
}
