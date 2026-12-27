using System.Text.Json;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Quarantine;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Quarantine.QuarantineWorld;

namespace Uninstaller.Core.Tests.Quarantine;

/// <summary>F-038 FR-7–FR-10: operations, parts, slots, Planned flushed before the action.</summary>
public sealed class QuarantineSessionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void LauncherAndTwoGames_ThreeOperations_OwnPrograms_AdditionalFlag_AC11()
    {
        var world = new QuarantineWorld();
        var store = world.CreateStore();
        var sessions = new[] { Info("Launcher"), Info("Game 1", additional: true), Info("Game 2", additional: true) }
            .Select(store.OpenSession).ToList();

        var manifests = sessions.Select((s, i) => s.Plan(File($@"C:\Users\u\AppData\Local\T{i}\a.txt")).Item!.ManifestPath).ToList();

        Assert.Equal(3, sessions.Select(s => s.OperationId).Distinct().Count());
        for (var i = 0; i < 3; i++)
        {
            using var header = JsonDocument.Parse(world.Lines(manifests[i])[0]);
            Assert.Equal(sessions[i].Info.Program.Name, header.RootElement.GetProperty("program").GetProperty("name").GetString());
            Assert.Equal(i > 0, header.RootElement.GetProperty("additional").GetBoolean());
        }
    }

    [Fact]
    public void OperationIds_StrictlyIncreasing_EvenWithinOneMillisecond_AC13()
    {
        var store = new QuarantineWorld().CreateStore();

        var ids = Enumerable.Range(0, 5).Select(_ => store.OpenSession(Info()).OperationId.ToString("D")).ToList();

        Assert.All(ids.Zip(ids.Skip(1)), pair => Assert.True(string.CompareOrdinal(pair.First, pair.Second) < 0, $"{pair.First} !< {pair.Second}"));
        Assert.All(ids, id => Assert.Equal(7, Guid.Parse(id).Version));
    }

    [Fact]
    public void SessionWithoutItems_WritesNothing_AC12()
    {
        var world = new QuarantineWorld();

        world.CreateStore().OpenSession(Info());

        Assert.True(world.Mutations.IsEmpty);
        Assert.False(world.Fs.Exists(CRoot));
    }

    [Fact]
    public void LeftoverInSlot3_NextSlotIs4_LeftoverUntouched_AC14()
    {
        var world = new QuarantineWorld();
        var session = world.CreateStore().OpenSession(Info());
        session.Plan(File(@"D:\a.txt"));
        var second = session.Plan(File(@"D:\b.txt")).Item!;
        var leftover = QuarantineLayout.RecordFolderOf(second.ManifestPath) + @"\files\3";
        world.Fs.AddFile(leftover, "crash");

        var third = session.Plan(File(@"D:\c.txt")).Item!;

        Assert.EndsWith(@"\files\2", second.SlotPath, StringComparison.Ordinal);
        Assert.Equal(QuarantineLayout.RecordFolderOf(second.ManifestPath) + @"\files\4", third.SlotPath);
        Assert.Equal("crash", System.Text.Encoding.UTF8.GetString(world.Fs.ReadAllBytes(leftover)));
        Assert.Empty(world.MutationsUnder(leftover));
    }

    [Fact]
    public async Task LongSource_SlotPathShort_SourceStoredWhole_AC15()
    {
        var world = new QuarantineWorld();
        var source = @"D:\" + string.Join('\\', Enumerable.Range(0, 60).Select(i => $"folder{i:000}x")) + @"\тест ""q"".txt";
        Assert.True(source.Length >= 600);
        var store = world.CreateStore();
        var session = store.OpenSession(Info());

        var item = session.Plan(File(source)).Item!;
        var records = await world.CreateStore().EnumerateAsync(Ct);

        Assert.Equal($@"{DRoot}\{session.OperationId:D}\files\1", item.SlotPath);
        Assert.Equal(source, records.Single().Parts.Single().Items.Single().Source);
    }

    [Fact]
    public async Task PlannedFlushFails_DiskFull_NoItem_NotInQuarantineAfterRestart_AC16()
    {
        var world = new QuarantineWorld();
        var session = world.CreateStore().OpenSession(Info());
        var first = session.Plan(File(@"D:\a.txt")).Item!;
        world.Fs.InjectFault(FakeFileSystemOperation.AppendLine, first.ManifestPath, IoErrorKind.DiskFull);

        var result = session.Plan(File(@"D:\b.txt"));
        var records = await world.CreateStore().EnumerateAsync(Ct);

        Assert.Null(result.Item);
        Assert.Equal(new QuarantineFailure(QuarantineFailureKind.ManifestWriteFailed, first.ManifestPath, IoErrorKind.DiskFull), result.Failure);
        var items = records.Single().Parts.Single().Items;
        Assert.DoesNotContain(items, i => i.Source == @"D:\b.txt");
        Assert.DoesNotContain(items, i => i.State == QuarantineItemState.InQuarantine);
    }

    [Fact]
    public async Task Complete_WritesOutcome_ItemNumberAndSlotNotReusedAfterFailure()
    {
        var world = new QuarantineWorld();
        var session = world.CreateStore().OpenSession(Info());
        var first = session.Plan(File(@"D:\a.txt")).Item!;
        world.Fs.InjectFault(FakeFileSystemOperation.AppendLine, first.ManifestPath, IoErrorKind.DiskFull);
        session.Plan(File(@"D:\b.txt"));

        var third = session.Plan(File(@"D:\c.txt")).Item!;
        var completed = session.Complete(first, QuarantineOutcome.Moved);
        var items = (await world.CreateStore().EnumerateAsync(Ct)).Single().Parts.Single().Items;

        Assert.Null(completed);
        Assert.Equal(3, third.Number);
        Assert.EndsWith(@"\files\3", third.SlotPath, StringComparison.Ordinal);
        Assert.Equal(QuarantineItemState.InQuarantine, items.Single(i => i.Number == 1).State);
        Assert.Equal(QuarantineItemState.Incomplete, items.Single(i => i.Number == 3).State);
    }

    [Fact]
    public void RegistryItem_GoesToSystemVolume_SlotKindsMustFit()
    {
        var world = new QuarantineWorld();
        var session = world.CreateStore().OpenSession(Info());

        var item = session.Plan(new QuarantinePlanRequest(QuarantineItemKind.RegistryKey, @"HKLM\SOFTWARE\Vendor", QuarantineSlotKind.Registry, 100)).Item!;

        Assert.Equal($@"{CRoot}\{session.OperationId:D}\registry\1.reg", item.SlotPath);
        Assert.Throws<ArgumentException>(() => session.Plan(new QuarantinePlanRequest(QuarantineItemKind.File, @"D:\a", QuarantineSlotKind.Registry, 1)));
        Assert.Throws<ArgumentException>(() => session.Plan(new QuarantinePlanRequest(QuarantineItemKind.Service, "svc", QuarantineSlotKind.Files, 1)));
    }
}
