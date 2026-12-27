using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using static Uninstaller.Core.Tests.Removal.RestoreFixture;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>F-036 FR-6 (F-040) with fakes (S-17): a damaged or unexpected copy of a reset is never written and never lost.</summary>
public sealed class AssociationRestoreTests
{
    private const string Extension = @"Software\Classes\.foo";

    [Fact]
    public async Task DamagedCopy_IsReportedAsCorrupt_NothingIsWritten()
    {
        var f = new RestoreFixture();
        f.Reg(Extension, name: string.Empty, content: [1, 2, 3, 4]);

        var summary = await f.Restore();

        var outcome = Assert.Single(summary.Items).Outcome;
        Assert.Equal(RestoreStatus.Corrupt, outcome.Status);
        Assert.False(f.Registry.KeyExists(Cu, View, Extension));
    }

    [Fact]
    public async Task CopyThatIsNotATextProgId_IsRejectedAsAnInvalidReset()
    {
        var f = new RestoreFixture();
        f.Reg(Extension, name: string.Empty, keys: [new("", [new RegistrySnapshotValue(string.Empty, new RegistryValueBytes(4, [1, 0, 0, 0]))])]);

        var summary = await f.Restore();

        var outcome = Assert.Single(summary.Items).Outcome;
        Assert.Equal(RestoreStatus.Rejected, outcome.Status);
        Assert.False(f.Registry.KeyExists(Cu, View, Extension));
    }
}
