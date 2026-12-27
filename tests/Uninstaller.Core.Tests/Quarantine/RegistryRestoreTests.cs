using System.Diagnostics;
using System.Text;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Tests.Removal;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Removal.RestoreFixture;

namespace Uninstaller.Core.Tests.Quarantine;

/// <summary>F-040 registry keys and values (FR-7, FR-13 – FR-17): fakes only (S-17).</summary>
[Collection(PerformanceCollection.Name)] // BUG-M7-05: has a wall-clock limit
public sealed class RegistryRestoreTests
{
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private static IReadOnlyList<Mutation> RegistryWrites(RestoreFixture f) =>
        [.. f.World.Mutations.All.Where(m => m.View is not null)];

    [Fact]
    public async Task ExistingKey_KeepBothIsSkip_KeyUntouched_AC6()
    {
        var f = new RestoreFixture();
        f.Reg();
        f.Registry.AddValue(Cu, View, Key, "v", RegistryValue.String("current"));
        var outcome = Assert.Single((await f.Restore(FileConflictPolicy.KeepBoth)).Items).Outcome;

        Assert.Equal(new RestoreOutcome(RestoreStatus.Conflict, "KeyExists"), outcome);
        Assert.Equal(RegistryValue.String("current"), f.Registry.GetValue(Cu, View, Key, "v"));
        Assert.Empty(RegistryWrites(f));
        Assert.Equal(QuarantineItemState.InQuarantine, Assert.Single(await f.Items()).State);
    }

    [Fact]
    public async Task Value_CreatedWithExactBytes_NeighbourUntouched_AC7()
    {
        var f = new RestoreFixture();
        f.Reg(Run, "App");
        f.Registry.AddValue(Cu, View, Run, "Other", RegistryValue.String("other.exe"));
        var outcome = Assert.Single((await f.Restore()).Items).Outcome;

        Assert.Equal(RestoreStatus.Restored, outcome.Status);
        Assert.Equal(Value.Value, f.Registry.GetValueBytes(Cu, View, Run, "App"));
        Assert.Equal(RegistryValue.String("other.exe"), f.Registry.GetValue(Cu, View, Run, "Other"));
    }

    [Fact]
    public async Task ExportWithForeignKey_CorruptAndNoRegistryWrite_AC11()
    {
        var f = new RestoreFixture();
        var good = RegFileWriter.Write(new(Cu, Key, [new("", [Value])]));
        var text = Encoding.Unicode.GetString(good) + "[HKEY_LOCAL_MACHINE\\SOFTWARE\\Microsoft\\Windows]\r\n\"x\"=\"y\"\r\n\r\n";
        f.Reg(content: Encoding.Unicode.GetBytes(text));
        var outcome = Assert.Single((await f.Restore()).Items).Outcome;

        Assert.Equal(RestoreStatus.Corrupt, outcome.Status);
        Assert.Empty(RegistryWrites(f));
        Assert.False(f.Registry.KeyExists(Cu, View, Key));
    }

    [Fact]
    public async Task DamagedCopy_TruncatedOrGarbage_CorruptAndNoRegistryWrite()
    {
        var f = new RestoreFixture();
        var truncated = f.Reg();
        var bytes = f.Fs.ReadAllBytes(truncated.SlotPath!);
        f.Fs.AddFile(truncated.SlotPath!, bytes[..^4]);
        var garbage = f.Reg(@"Software\Acme\Other", content: [.. Enumerable.Repeat((byte)0x41, 64)]);
        var summary = await f.Restore();

        Assert.All(summary.Items, i => Assert.Equal(new RestoreOutcome(RestoreStatus.Corrupt, "InvalidExport"), i.Outcome));
        Assert.Equal(2, summary.Items.Count);
        Assert.Empty(RegistryWrites(f));
        Assert.True(f.Fs.Exists(garbage.SlotPath!));
        Assert.All(await f.Items(), i => Assert.Equal(QuarantineItemState.InQuarantine, i.State));
    }

    [Fact]
    public async Task CurrentUserOfAnotherSid_RejectedDifferentUser_AC21()
    {
        var f = new RestoreFixture();
        f.Reg(sid: "S-1-5-21-1-2-3-4242");
        var outcome = Assert.Single((await f.Restore()).Items).Outcome;

        Assert.Equal(new RestoreOutcome(RestoreStatus.Rejected, "DifferentUser"), outcome);
        Assert.Empty(RegistryWrites(f));
    }

    [Fact]
    public async Task PartiallyDeleted_AddsOnlyMissingAndReportsDifferences_AC22()
    {
        var f = new RestoreFixture();
        RegistrySnapshotValue V(int n) => new("v", new RegistryValueBytes(4, [(byte)n, 0, 0, 0]));
        f.Reg(keys: [new("", []), new("A", [V(5)]), new("B", [V(2)]), new("C", []), new("D", [V(7)])], partial: true);
        f.Registry.AddKey(Cu, View, Key).AddValueBytes(Cu, View, Key + @"\B", "v", 4, [1, 0, 0, 0]).AddKey(Cu, View, Key + @"\C");
        var outcome = Assert.Single((await f.Restore()).Items).Outcome;

        Assert.Equal(RestoreStatus.Restored, outcome.Status);
        Assert.Equal([Key + @"\B\v"], outcome.Details!);
        Assert.Equal(V(5).Value, f.Registry.GetValueBytes(Cu, View, Key + @"\A", "v"));
        Assert.Equal(V(7).Value, f.Registry.GetValueBytes(Cu, View, Key + @"\D", "v"));
        Assert.Equal(V(1).Value, f.Registry.GetValueBytes(Cu, View, Key + @"\B", "v"));
        Assert.Empty(f.Registry.GetValueNames(Cu, View, Key + @"\C"));
    }

    [Fact]
    public async Task FailureMidway_KeepsWrittenAndReportsRemaining_AC23()
    {
        var f = new RestoreFixture();
        f.Reg(keys: [new("", [Value]), .. Enumerable.Range(1, 5).Select(i => new RegistrySnapshotKey($"K{i}", [Value]))]);
        f.Registry.InjectFault(FakeRegistryOperation.CreateKey, Cu, View, Key + @"\K3", IoErrorKind.AccessDenied);
        var outcome = Assert.Single((await f.Restore()).Items).Outcome;

        Assert.Equal(RestoreStatus.Partial, outcome.Status);
        Assert.Equal("AccessDenied", outcome.Reason);
        Assert.Contains(Key + @"\K3", outcome.Details!);
        Assert.Contains(Key + @"\K5", outcome.Details!);
        Assert.True(f.Registry.KeyExists(Cu, View, Key + @"\K2"));
        Assert.DoesNotContain(f.World.Mutations.All, m => m.IsHardDeletion);
        Assert.Equal(QuarantineItemState.InQuarantine, Assert.Single(await f.Items()).State);
    }

    [Fact]
    public async Task ThousandKeysTenThousandValues_OnFake_NFR2()
    {
        var f = new RestoreFixture();
        f.Reg(keys: [new("", []), .. Enumerable.Range(1, 1000).Select(i =>
            new RegistrySnapshotKey($"K{i}", [.. Enumerable.Range(0, 10).Select(n => Value with { Name = $"v{n}" })]))]);
        var timer = Stopwatch.StartNew();
        var outcome = Assert.Single((await f.Restore()).Items).Outcome;
        timer.Stop();

        Assert.Equal(RestoreStatus.Restored, outcome.Status);
        Assert.Equal(Value.Value, f.Registry.GetValueBytes(Cu, View, Key + @"\K1000", "v9"));
        Assert.True(timer.Elapsed <= TimeSpan.FromSeconds(3), timer.Elapsed.ToString());
    }

    [Fact]
    public async Task View32WithUnmappedPhysicalKey_InvalidMetadata_NoRegistryWrite()
    {
        var f = new RestoreFixture();
        const string key = @"SOFTWARE\Foo";
        var bytes = RegFileWriter.Write(new(RegistryHive.LocalMachine, key, [new("", [Value])]));
        var handle = f.Session.Plan(new(QuarantineItemKind.RegistryKey, @"HKLM\" + key, QuarantineSlotKind.Registry, bytes.Length)
        {
            Data = RegistryItemData.Encode(new Core.Paths.RegistryPath(RegistryHive.LocalMachine, key, RegistryView.Registry32, key), null),
        }).Item!;
        f.Fs.AddFile(handle.SlotPath!, bytes);
        Assert.Null(f.Session.Complete(handle, QuarantineOutcome.Moved));
        var outcome = Assert.Single((await f.Restore()).Items).Outcome;

        Assert.Equal(new RestoreOutcome(RestoreStatus.Corrupt, "InvalidMetadata"), outcome);
        Assert.Empty(RegistryWrites(f));
    }

    [Fact]
    public async Task ValueAppearsDuringWrite_ConflictNotFailure_R1_4()
    {
        var f = new RestoreFixture();
        f.Registry.AddKey(Cu, View, Run);
        f.Reg(Run, "App");
        f.Registry.InjectFault(FakeRegistryOperation.SetValue, Cu, View, Run, IoErrorKind.AlreadyExists);
        var outcome = Assert.Single((await f.Restore()).Items).Outcome;

        Assert.Equal(new RestoreOutcome(RestoreStatus.Conflict, "ValueExists"), outcome);
        Assert.Equal(QuarantineItemState.InQuarantine, Assert.Single(await f.Items()).State);
    }
}
