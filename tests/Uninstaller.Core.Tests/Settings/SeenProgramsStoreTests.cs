using Uninstaller.Core.Settings;
using Uninstaller.Core.Tests.Storage;

namespace Uninstaller.Core.Tests.Settings;

public sealed class SeenProgramsStoreTests
{
    [Fact]
    public void NoFile_Null_SavedListIsReadBack()
    {
        var world = new StorageWorld();
        var store = world.CreateSeenProgramsStore();

        Assert.Null(store.Load());
        store.Save(["reg:HKLM:64:A", "pfn:b"]);
        Assert.Equal(["reg:HKLM:64:A", "pfn:b"], world.CreateSeenProgramsStore().Load()!);
    }
}
