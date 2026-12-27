using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>The ways the copy of a service, a task or a firewall rule may be spoiled in the quarantine: the answer is the same for all three.</summary>
internal static class SlotCopies
{
    public static TheoryData<string, RestoreStatus, string> Spoiled => new()
    {
        { "damaged", RestoreStatus.Corrupt, "InvalidExport" },
        { "missing", RestoreStatus.Missing, "MissingSlot" },
        { "link", RestoreStatus.Corrupt, "InvalidExport" },
        { "folder is a link", RestoreStatus.Corrupt, "UnsafeSlot" },
        { "unreadable", RestoreStatus.Corrupt, "InvalidExport" },
    };

    public static void Spoil(FakeFileSystem files, string slot, string how)
    {
        switch (how)
        {
            case "damaged":
                files.WriteAllBytesAtomic(slot, new byte[] { 1, 2, 3, 4 });
                break;
            case "missing":
                files.DeleteFile(slot);
                break;
            case "link":
                files.AddFile(@"C:\Elsewhere\copy", files.ReadAllBytes(slot));
                files.DeleteFile(slot);
                files.AddSymbolicLink(slot, @"C:\Elsewhere\copy", isDirectory: false);
                break;
            case "folder is a link":
                files.AddFile(@"C:\Elsewhere\" + System.IO.Path.GetFileName(slot), files.ReadAllBytes(slot));
                files.ReplaceWithJunction(System.IO.Path.GetDirectoryName(slot)!, @"C:\Elsewhere");
                break;
            case "unreadable":
                files.InjectFault(FakeFileSystemOperation.ReadAllBytes, slot, IoErrorKind.AccessDenied);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(how), how, null);
        }
    }

    /// <summary>Another valid content of the SAME size (padded with white space): the size does not give the substitution away.</summary>
    public static void Substitute(FakeFileSystem files, string slot, byte[] content)
    {
        var size = files.ReadAllBytes(slot).Length;
        Assert.True(content.Length <= size, $"The substitute is longer than the copy: {content.Length} > {size}.");
        files.WriteAllBytesAtomic(slot, (byte[])[.. content, .. Enumerable.Repeat((byte)' ', size - content.Length)]);
    }

    /// <summary>Records a removal never writes: the manifest is a file that anybody could have changed.</summary>
    public static IEnumerable<QuarantineItem> NotOurs(QuarantineItem item) =>
    [
        item with { Kind = QuarantineItemKind.File },
        item with { Slot = null },
        item with { Slot = @"files\1" },
        item with { Slot = item.Slot!.Replace(@"\1", @"\..\1", StringComparison.Ordinal) },
        item with { ValueName = "Value" },
        item with { Source = " " },
        item with { RootPath = item.RootPath.Replace(@"C:\", @"D:\", StringComparison.Ordinal) },
    ];

    /// <summary>None of <see cref="NotOurs"/> is restored or reconciled.</summary>
    public static async Task AssertOnlyOursAreUsedAsync(QuarantineItem item, QuarantineStore store, IRestoreHandler handler, IQuarantineReconcileRule rule, RemovalFixture fixture)
    {
        Assert.True(rule.AppliesTo(item));
        foreach (var other in NotOurs(item))
        {
            var outcome = await handler.RestoreAsync(new(other, FileConflictPolicy.Skip, new() { Index = fixture.Index, IsRestore = true }) { Store = store });

            Assert.Equal((RestoreStatus.Corrupt, "InvalidMetadata"), (outcome.Status, outcome.Reason));
            Assert.False(rule.AppliesTo(other));
            Assert.Null(rule.Reconcile(other, fixture.Fs));
        }
    }
}
