using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Quarantine;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Quarantine.QuarantineWorld;

namespace Uninstaller.Core.Tests.Quarantine;

public sealed class RegistryReconcileTests
{
    private const RegistryHive Cu = RegistryHive.CurrentUser;
    private const RegistryView View = RegistryView.Registry64;
    private const string App = @"Software\Acme\App";
    private readonly QuarantineWorld _world = new();
    private FakeRegistry Registry => _world.System.Registry;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<QuarantineItem> Restart()
    {
        _world.Fs.OnOperation = null;
        _world.Rules.Add(new RegistryReconcileRule(Registry, _world.System.Environment));
        var store = _world.CreateStore();
        var before = _world.Mutations.Removals.Count;
        await store.ReconcileAsync();
        Assert.Equal(before, _world.Mutations.Removals.Count);
        return Assert.Single(Assert.Single(Assert.Single(await store.EnumerateAsync(Ct)).Parts).Items);
    }

    [Theory]
    [InlineData(true, QuarantineReasons.InterruptedNotMoved)]
    [InlineData(false, QuarantineReasons.InterruptedNotFound)]
    public async Task CrashBeforeDelete_ReportsOriginalOrMissingCopy(bool slotWritten, string reason)
    {
        Registry.AddKey(Cu, View, App);
        var session = _world.CreateStore().OpenSession(Info());
        _world.Fs.OnOperation = (op, path) =>
        {
            if (path.EndsWith(".reg", StringComparison.Ordinal)
                && op == (slotWritten ? FakeFileSystemOperation.ReadAllBytes : FakeFileSystemOperation.AtomicWriteTemp))
            {
                throw new InvalidOperationException("Simulated crash");
            }
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.QuarantineKeyAsync(_world.Key(@"HKCU\" + App), Ct));
        if (!slotWritten)
        {
            Registry.DeleteKeyTree(Cu, View, App);
        }

        var item = await Restart();
        Assert.Equal(QuarantineItemState.Failed, item.State);
        Assert.Equal(reason, item.ReasonCode);
    }

    [Theory]
    [InlineData(false, false, QuarantineItemState.InQuarantine)]
    [InlineData(true, false, QuarantineItemState.PartiallyDeleted)]
    [InlineData(false, true, QuarantineItemState.Failed)]
    public async Task LostOutcome_RestartChecksCompleteCopy(bool partial, bool truncate, QuarantineItemState state)
    {
        Registry.AddKey(Cu, View, App + @"\Child");
        if (partial)
        {
            Registry.FailDeleteTreeAfter(Cu, View, App, 1, IoErrorKind.AccessDenied);
        }

        var session = _world.CreateStore().OpenSession(Info());
        _world.Fs.OnOperation = (op, path) =>
        {
            if (op == FakeFileSystemOperation.ReadAllBytes && path.EndsWith(".reg", StringComparison.Ordinal))
            {
                _world.Fs.InjectFault(FakeFileSystemOperation.AppendLine, $@"{CRoot}\{session.OperationId:D}\manifest.jsonl", IoErrorKind.DiskFull);
            }
        };
        var result = await session.QuarantineKeyAsync(_world.Key(@"HKCU\" + App), Ct);
        Assert.True(result.StopOperation);
        if (truncate)
        {
            _world.Fs.OnOperation = null;
            var slot = result.Item!.SlotPath!;
            var bytes = _world.Fs.ReadAllBytes(slot);
            var boundary = System.Text.Encoding.Unicode.GetString(bytes).LastIndexOf('[');
            var prefix = bytes[..(boundary * 2)];
            Assert.Single(RegFileReader.TryRead(prefix, out _)!.Keys);
            _world.Fs.AddFile(slot, prefix);
        }

        var item = await Restart();
        Assert.Equal(state, item.State);
        if (truncate)
        {
            Assert.Equal(QuarantineReasons.InterruptedNotFound, item.ReasonCode);
        }
    }

    [Fact]
    public void TamperedMetadata_NeverConsultsRegistry()
    {
        var rule = new RegistryReconcileRule(Registry, _world.System.Environment);
        var data = RegistryItemData.Encode(_world.Key(@"HKCU\" + App), UserSid);
        var item = new QuarantineItem(Guid.NewGuid(), 1, CRoot + @"\record\manifest.jsonl", CRoot,
            QuarantineItemKind.RegistryKey, "RegistryKey", @"HKCU\" + App, null, null, 0, 100, @"registry\1.reg",
            data, QuarantineItemState.Incomplete, null);
        Assert.True(rule.AppliesTo(item));
        QuarantineItem[] poisoned =
        [
            item with { Slot = @"files\1" },
            item with { Slot = @"..\x.reg" },
            item with { Source = @"HKCU\Other" },
            item with { RootPath = DRoot },
            item with { Data = new Dictionary<string, string>(data) { ["sid"] = "S-1-5-18" } },
            item with { Data = new Dictionary<string, string>(data) { ["hive"] = "HKCR" }, Source = @"HKCR\" + App },
            item with { Data = new Dictionary<string, string>(data) { ["key"] = "" }, Source = @"HKCU\" },
            item with { Data = new Dictionary<string, string>(data) { ["key"] = @"Software\.." }, Source = @"HKCU\Software\.." },
        ];
        foreach (var bad in poisoned)
        {
            Assert.False(rule.AppliesTo(bad));
            Assert.Null(rule.Reconcile(bad, _world.Fs));
        }

        Assert.Empty(Registry.QueryLog);
    }
}
