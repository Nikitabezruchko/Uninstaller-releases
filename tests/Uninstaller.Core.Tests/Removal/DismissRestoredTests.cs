using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>P-94: the restored part of a record - it is hidden only when the user says so.</summary>
public sealed class DismissRestoredTests
{
    [Fact]
    public async Task FullyRestoredRegistryRecord_CanBeRemoved()
    {
        var f = new RestoreFixture();
        f.Reg();
        await f.Restore();
        f.Session.End();

        Assert.True(await f.Store.DismissRestoredAsync(f.Id, RestoreFixture.Ct));

        Assert.Empty(await f.Store.EnumerateAsync(RestoreFixture.Ct));
    }

    /// <summary>Files only: a restored file leaves an empty slot, so nothing on disk keeps the record - its state has to.</summary>
    [Fact]
    public async Task ErasingWhatIsStillHeld_KeepsTheRestoredItemsOfTheRecord()
    {
        var f = new RestoreFixture();
        var restored = f.File();
        f.File(RestoreFixture.App + @"\b.txt");
        await f.Restore(selection: new RestoreId(restored.ManifestPath, restored.Number));
        f.Session.End();
        var held = (await f.Store.EnumerateAsync(RestoreFixture.Ct)).Single().Parts.SelectMany(p => p.Items)
            .Where(i => i.State == QuarantineItemState.InQuarantine).ToList();

        await f.Store.PurgeItemsAsync(held, QuarantinePurgeReasons.Manual, static _ => true, static (_, _) => { }, RestoreFixture.Ct);
        Assert.False(await f.Store.RemoveFinishedRecordAsync(f.Id, RestoreFixture.Ct));

        var items = (await f.Store.EnumerateAsync(RestoreFixture.Ct)).Single().Parts.SelectMany(p => p.Items);
        Assert.Equal([QuarantineItemState.Restored, QuarantineItemState.Purged], items.OrderBy(i => i.Number).Select(i => i.State));
    }
}
