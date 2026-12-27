using System.Diagnostics;
using System.Text;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Quarantine;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Quarantine.QuarantineWorld;

namespace Uninstaller.Core.Tests.Quarantine;

public sealed class RegistryQuarantineTests
{
    private const RegistryHive Cu = RegistryHive.CurrentUser;
    private const RegistryView View = RegistryView.Registry64;
    private const string App = @"Software\Acme\App";
    private readonly QuarantineWorld _world = new();
    private FakeRegistry Registry => _world.System.Registry;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private QuarantineSession Session(QuarantineMode mode = QuarantineMode.Quarantine) =>
        _world.CreateStore().OpenSession(Info(mode: mode));

    private Task<RegistryQuarantineResult> Run(QuarantineSession? session = null) =>
        (session ?? Session()).QuarantineKeyAsync(_world.Key(@"HKCU\" + App), Ct);

    [Theory]
    [InlineData(QuarantineMode.Quarantine)]
    [InlineData(QuarantineMode.PermanentByUserChoice)]
    public async Task Key_ExportsExactBytesBeforeDeleting_InBothModes(QuarantineMode mode)
    {
        const string settings = App + @"\Settings";
        RegistryValue[] values = [RegistryValue.String("default"), RegistryValue.ExpandString(@"%APPDATA%\x"),
            RegistryValue.MultiString("a", "", "b"), RegistryValue.Binary(0, 255), RegistryValue.DWord(42),
            RegistryValue.QWord(123), RegistryValue.None(0), RegistryValue.Raw(0x55, 9), RegistryValue.String("")];
        var expected = new List<RegistrySnapshotValue>();
        foreach (var value in values)
        {
            var name = expected.Count == 0 ? "" : $"v{expected.Count}";
            Registry.AddValue(Cu, View, settings, name, value);
            expected.Add(new(name, Registry.GetValueBytes(Cu, View, settings, name)!));
        }

        var session = Session(mode);
        var slot = $@"{CRoot}\{session.OperationId:D}\registry\1.reg";
        var verified = false;
        _world.Fs.OnOperation = (op, path) =>
        {
            if (op == FakeFileSystemOperation.ReadAllBytes && path == slot)
            {
                Assert.Empty(_world.Mutations.Removals);
                verified = true;
            }
        };
        var result = await Run(session);
        _world.Fs.OnOperation = null;
        Assert.True(verified);
        Assert.Equal(RegistryQuarantineStatus.Quarantined, result.Status);
        Assert.False(Registry.KeyExists(Cu, View, App));
        Assert.Equal(slot, result.Item!.SlotPath);
        var bytes = _world.Fs.ReadAllBytes(slot);
        var text = Encoding.Unicode.GetString(bytes);
        Assert.StartsWith("\uFEFFWindows Registry Editor Version 5.00\r\n", text, StringComparison.Ordinal);
        Assert.Contains("hex(2):", text, StringComparison.Ordinal);
        Assert.Contains("@=\"default\"", text, StringComparison.Ordinal);
        var snapshot = new RegistrySnapshot(Cu, App, [new("", []), new("Settings", expected)]);
        Assert.True(snapshot.ContentEquals(RegFileReader.TryRead(bytes, out var error)!), error);
        var mutations = _world.Mutations.All;
        var write = Assert.Single(mutations, m => m.Target == slot && m.Kind == MutationKind.WriteFileAtomic);
        Assert.Equal(2, mutations.Count(m => m.Kind == MutationKind.AppendLine && m.Sequence < write.Sequence));
        Assert.True(write.Sequence < Assert.Single(_world.Mutations.Removals).Sequence);
        var item = Assert.Single(Assert.Single(Assert.Single(await _world.CreateStore().EnumerateAsync(Ct)).Parts).Items);
        Assert.Equal(QuarantineItemState.InQuarantine, item.State);
        Assert.Equal(bytes.Length, item.SizeBytes);
        Assert.Equal("HKCU", item.Data["hive"]);
        Assert.Equal("64", item.Data["view"]);
        Assert.Equal(App, item.Data["key"]);
        Assert.Equal(UserSid, item.Data["sid"]);
        Assert.All(Registry.QueryLog, q => Assert.True(q.Hive == Cu && q.View == View));
    }

    [Fact]
    public async Task LastValue_LeavesEmptyKey()
    {
        const string shared = @"Software\Acme\Shared";
        Registry.AddValue(Cu, View, shared, "", RegistryValue.String("value"));
        var result = await Session().QuarantineValueAsync(_world.Key(@"HKCU\" + shared), "", Ct);
        Assert.Equal(RegistryQuarantineStatus.Quarantined, result.Status);
        Assert.Empty(Registry.GetValueNames(Cu, View, shared));
    }

    [Theory]
    [InlineData(true, RegistryQuarantineError.ReadFailed)]
    [InlineData(false, RegistryQuarantineError.AccessDenied)]
    public async Task DeniedChild_StopsBeforePlan(bool read, RegistryQuarantineError expected)
    {
        const string locked = App + @"\Locked";
        Registry.AddKey(Cu, View, locked);
        if (read)
        {
            Registry.DenyAccess(Cu, View, locked);
        }
        else
        {
            Registry.DenyDelete(Cu, View, locked);
        }

        var result = await Run();
        Assert.Equal(expected, result.Error);
        Assert.Equal(@"HKCU\" + locked, result.ProblemKey);
        Assert.True(_world.Mutations.IsEmpty);
    }

    [Fact]
    public async Task MissingKey_NoRecord()
    {
        Assert.Equal(RegistryQuarantineError.NotFound, (await Run()).Error);
        Assert.True(_world.Mutations.IsEmpty);
    }

    [Fact]
    public async Task LinkedRoot_NoRegistryChanges()
    {
        Registry.AddKey(Cu, View, App);
        _world.Fs.AddJunction(CRoot, @"C:\Windows");
        Assert.Equal(RegistryQuarantineError.QuarantineUnavailable, (await Run()).Error);
        Assert.Empty(_world.Mutations.Removals);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedOrCorruptBackup_NeverDeletes(bool diskFull)
    {
        Registry.AddValue(Cu, View, App, "", RegistryValue.String("abc"));
        var session = Session();
        var slot = $@"{CRoot}\{session.OperationId:D}\registry\1.reg";
        if (diskFull)
        {
            _world.Fs.InjectFault(FakeFileSystemOperation.AtomicWriteTemp, slot, IoErrorKind.DiskFull);
        }
        else
        {
            _world.Fs.OnOperation = (op, path) =>
            {
                if (op == FakeFileSystemOperation.ReadAllBytes && path == slot)
                {
                    _world.Fs.OnOperation = null;
                    var bytes = _world.Fs.ReadAllBytes(path);
                    var index = Encoding.Unicode.GetString(bytes).IndexOf("abc", StringComparison.Ordinal);
                    bytes[2 * index] ^= 1;
                    _world.Fs.AddFile(path, bytes);
                }
            };
        }

        var result = await Run(session);
        Assert.Equal(diskFull ? RegistryQuarantineError.BackupWriteFailed : RegistryQuarantineError.BackupVerificationFailed, result.Error);
        if (diskFull)
        {
            Assert.Equal(IoErrorKind.DiskFull, result.IoError);
        }

        Assert.Contains("Failed", _world.Lines(result.Item!.ManifestPath)[2], StringComparison.Ordinal);
        Assert.Empty(_world.Mutations.Removals);
        Assert.Equal(0, Registry.CallCount(FakeRegistryOperation.DeleteKeyTree));
    }

    [Theory]
    [InlineData(0, IoErrorKind.AccessDenied, RegistryQuarantineStatus.Failed)]
    [InlineData(2, IoErrorKind.AccessDenied, RegistryQuarantineStatus.PartiallyDeleted)]
    [InlineData(2, IoErrorKind.NotFound, RegistryQuarantineStatus.PartiallyDeleted)]
    [InlineData(6, IoErrorKind.NotFound, RegistryQuarantineStatus.Quarantined)]
    public async Task InterruptedTree_FullBackupAndAccurateRemainder(int deleted, IoErrorKind failure, RegistryQuarantineStatus status)
    {
        for (var i = 0; i < 5; i++)
        {
            Registry.AddKey(Cu, View, $@"{App}\child{i}");
        }

        Registry.FailDeleteTreeAfter(Cu, View, App, deleted, failure);
        var result = await Run();
        Assert.Equal(status, result.Status);
        Assert.Equal(6, RegFileReader.TryRead(_world.Fs.ReadAllBytes(result.Item!.SlotPath!), out _)!.Keys.Count);
        if (deleted == 6)
        {
            Assert.False(Registry.KeyExists(Cu, View, App));
            Assert.Contains("Moved", _world.Lines(result.Item.ManifestPath)[2], StringComparison.Ordinal);
        }
        else if (deleted > 0)
        {
            Assert.True(result.RemainingComplete);
            Assert.Equal(4, result.Remaining.Count);
            Assert.Equal(["", .. Registry.GetSubKeyNames(Cu, View, App)], result.Remaining);
            var outcome = _world.Lines(result.Item.ManifestPath)[2];
            Assert.Contains("PartiallyDeleted", outcome, StringComparison.Ordinal);
            Assert.Contains("\"remainingCount\":4", outcome, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task DeniedValueWrite_NoPlanOrDelete()
    {
        Registry.AddValue(Cu, View, App, "name", RegistryValue.String("keep")).DenyWrite(Cu, View, App);
        var result = await Session().QuarantineValueAsync(_world.Key(@"HKCU\" + App), "name", Ct);
        Assert.Equal(RegistryQuarantineError.AccessDenied, result.Error);
        Assert.True(_world.Mutations.IsEmpty);
    }

    [Fact]
    public async Task InterruptedTree_UnknownRemainderIsRecoverable()
    {
        Registry.AddKey(Cu, View, App + @"\Child").FailDeleteTreeAfter(Cu, View, App, 1, IoErrorKind.AccessDenied);
        _world.Fs.OnOperation = (op, path) =>
        {
            if (op == FakeFileSystemOperation.ReadAllBytes && path.EndsWith(".reg", StringComparison.Ordinal))
            {
                Registry.InjectFault(FakeRegistryOperation.GetKeyInfo, Cu, View, App, IoErrorKind.AccessDenied);
            }
        };

        var result = await Run();
        Assert.Equal(RegistryQuarantineStatus.PartiallyDeleted, result.Status);
        Assert.False(result.RemainingComplete);
    }

    [Fact]
    public async Task ThousandChildren_TenThousandValues_WithinThreeSeconds()
    {
        for (var i = 0; i < 1000; i++)
        {
            for (var j = 0; j < 10; j++)
            {
                Registry.AddValue(Cu, View, $@"{App}\child{i}", $"v{j}", RegistryValue.DWord((uint)j));
            }
        }

        var timer = Stopwatch.StartNew();
        var result = await Run();
        Assert.Equal(RegistryQuarantineStatus.Quarantined, result.Status);
        Assert.True(timer.Elapsed <= TimeSpan.FromSeconds(3), timer.Elapsed.ToString());
    }
}
