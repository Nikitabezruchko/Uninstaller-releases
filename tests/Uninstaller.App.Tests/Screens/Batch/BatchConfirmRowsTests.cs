using System.Windows.Controls;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Uninstaller.App.Controls;
using Uninstaller.App.Screens.Batch;
using Uninstaller.App.Screens.Programs;
using Uninstaller.App.Services;
using Uninstaller.App.Tests.Ui;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Uninstall;
using static Uninstaller.App.Tests.Screens.Programs.ProgramTestData;

namespace Uninstaller.App.Tests.Screens.Batch;

/// <summary>P-99: the lines of the batch confirmation show the tile and the known size, as the main list does.</summary>
public sealed class BatchConfirmRowsTests
{
    private static BatchConfirmViewModel Dialog(params InstalledProgram[] queue) => new(
        queue, Substitute.For<IUninstallerCheck>(), [], Substitute.For<IUiDispatcher>(), Localizer(AppLanguage.En), NullLogger.Instance);

    [Fact]
    public void Rows_KeepOrderAndNumbers_WithTheTileOfTheList_AndOnlyKnownSizes()
    {
        var l = Localizer(AppLanguage.En);
        var dialog = Dialog(
            P("z", "Zeta", size: 5_000_000),
            P("a", "Alpha", size: 5_000_000, sizeState: SizeState.AtLeast),
            P("m", "Mu", sizeState: SizeState.Calculating),
            P("u", "Upsilon"));

        var items = dialog.Content.Items;

        Assert.Equal([1, 2, 3, 4], items.Select(i => i.Number));
        Assert.Equal(["Zeta", "Alpha", "Mu", "Upsilon"], items.Select(i => i.Name));
        var size = RowFormatter.Bytes(5_000_000, l);
        Assert.Equal([size, "≥ " + size, "", ""], items.Select(i => i.SizeText));
        Assert.All(items, i => Assert.Equal(PlaceholderTile.For(i.Name), (i.Row.Letter, i.Row.TileIndex)));
        Assert.All(items, i => Assert.False(i.Row.IsCheckVisible));
    }

    [Fact]
    public void Template_ShowsATileThatAsksForTheIcon_AndTheSize()
    {
        var body = Dialog(P("z", "Zeta", size: 5_000_000), P("u", "Upsilon")).Content;

        WpfApplication.Ensure();
        WpfHost.Run(() =>
        {
            var root = WpfHost.CreateRoot();
            root.Resources.MergedDictionaries.Add(WpfHost.Load("Screens/Batch/BatchTemplates.xaml"));
            root.Children.Add(new ContentControl { Content = body });
            WpfHost.Arrange(root, 480, 500);

            var tiles = WpfHost.Descendants<IconTile>(root).ToList();
            Assert.Equal(["Z", "U"], tiles.Select(t => t.Letter));
            Assert.All(tiles, t =>
            {
                Assert.True(Frost.GetIconRequest(t));
                Assert.IsType<ProgramRowViewModel>(t.DataContext);
            });
            Assert.Contains(WpfHost.Descendants<TextBlock>(root), t => t.Text == body.Items[0].SizeText);
        });
    }
}
