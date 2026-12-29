using Uninstaller.Core.Findings;
using Uninstaller.Core.Removal;
using static Uninstaller.Core.Tests.Removal.RemovalFixture;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>P-93 item 4: a folder / key that goes only when empty is tried after what lies inside it, on fakes (S-17).</summary>
public sealed class EmptyContainerOrderTests
{
    private const string Publisher = @"C:\ProgramData\Leppsoft";
    private const string Product = Publisher + @"\Soundpad";

    private readonly RemovalFixture _f = new();

    private static Finding IfEmpty(Finding finding) => finding.WithContents(ContentPlan.Create(ContentMode.IfEmpty, [], [], false));

    [Fact]
    public async Task OuterFolderListedFirst_IsStillRemovedAfterTheInnerOne()
    {
        _f.Fs.AddDirectory(Product).AddFile(Product + @"\a.log", [1]);
        var outer = IfEmpty(_f.File(Publisher, folder: true));
        var inner = Whole(_f.File(Product, folder: true));

        var summary = await _f.Execute(outer, inner);

        Assert.All(summary.Items, i => Assert.Equal(RemovalStatus.Quarantined, i.Status));
        Assert.Null(_f.Fs.GetEntry(Publisher));
    }

    [Fact]
    public async Task NestedEmptyContainers_GoDeepestFirst()
    {
        _f.Fs.AddDirectory(Product + @"\Logs");
        var summary = await _f.Execute(IfEmpty(_f.File(Publisher, folder: true)), IfEmpty(_f.File(Product, folder: true)),
            Whole(_f.File(Product + @"\Logs", folder: true)));

        Assert.All(summary.Items, i => Assert.Equal(RemovalStatus.Quarantined, i.Status));
        Assert.Null(_f.Fs.GetEntry(Publisher));
    }

    [Fact]
    public async Task OuterKeyListedFirst_IsStillRemovedAfterTheInnerOne()
    {
        _f.Registry.AddKey(Cu, View, @"Software\Leppsoft\Soundpad");
        var outer = IfEmpty(_f.Find(new RegistryKeyTarget(_f.World.Key(@"HKCU\Software\Leppsoft"))));
        var inner = Whole(_f.Find(new RegistryKeyTarget(_f.World.Key(@"HKCU\Software\Leppsoft\Soundpad"))));

        var summary = await _f.Execute(outer, inner);

        Assert.All(summary.Items, i => Assert.Equal(RemovalStatus.Quarantined, i.Status));
        Assert.False(_f.Registry.KeyExists(Cu, View, @"Software\Leppsoft"));
    }
}
