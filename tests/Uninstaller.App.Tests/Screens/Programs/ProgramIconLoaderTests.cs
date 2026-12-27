using Uninstaller.App.Screens.Programs;
using Uninstaller.App.Services;
using Uninstaller.App.Tests.Localization;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs.Icons;
using Uninstaller.App.Tests.Ui;
using Uninstaller.Core.Settings;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;
using static Uninstaller.App.Tests.Screens.Programs.ProgramTestData;

namespace Uninstaller.App.Tests.Screens.Programs;

/// <summary>F-021 FR-4, FR-5, FR-9, FR-11, AC-10 on the App side: row requests, cancellation, frozen images. Fakes only (S-17).</summary>
[Collection(CultureCollection.Name)]
public sealed class ProgramIconLoaderTests : IDisposable
{
    private readonly CultureScope _culture = new();
    private readonly FakeSystem _system = FakeSystem.CreateDefault("u");
    private readonly FakeIconExtractor _extractor = new();
    private readonly ManualDispatcher _ui = new();
    private readonly ProgramIconLoader _loader;
    private readonly Core.Programs.Icons.ProgramIconService _service;

    public ProgramIconLoaderTests()
    {
        _service = new ProgramIconService(
            new IconSourceResolver(new PathNormalizer(_system.Environment, _system.FileSystem), _system.Environment, _system.FileSystem),
            _extractor, new ListLogger<ProgramIconService>(), parallelism: 1);
        _loader = new ProgramIconLoader(_service, new IconImageFactory(), _ui, new ListLogger<ProgramIconLoader>());
    }

    public void Dispose() => _culture.Dispose();

    private ProgramRowViewModel Row(string id, string iconPath, string? iconSpec = null)
    {
        _system.FileSystem.AddFile(iconPath);
        return new ProgramRowViewModel(P(id, id, icon: iconSpec ?? iconPath), Localizer(AppLanguage.En));
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "Timed out waiting for the condition.");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [InlineData(1.0, 36)]
    [InlineData(1.25, 45)]
    [InlineData(1.5, 54)]
    [InlineData(1.75, 72)]
    [InlineData(2.0, 72)]
    [InlineData(3.0, 72)]
    public void PixelSize_FollowsTheMonitorScale(double scale, int expected) => Assert.Equal(expected, ProgramIconLoader.PixelSizeFor(scale));

    [Fact]
    public async Task Request_PutsAFrozenImageIntoTheRow_OnTheUiThread()
    {
        var row = Row("a", @"C:\Apps\a.exe");
        _extractor.Returns(@"C:\Apps\a.exe", 0, new IconData(IconFormat.Bgra32, new byte[2 * 2 * 4], 2, 2));

        _loader.Request(row, 1.25);
        await WaitForAsync(() => _ui.PendingCount == 1);
        Assert.Null(row.Icon); // nothing is assigned off the UI thread
        _ui.RunAll();

        Assert.NotNull(row.Icon);
        Assert.True(row.Icon.IsFrozen);
        Assert.Equal(45, _extractor.Calls.Single().PixelSize);
        _loader.Request(row, 1.25); // the same size again: not asked twice
        Assert.Single(_extractor.Calls);
    }

    [Fact]
    public async Task ARowThatLeftTheScreenBeforeItsExtraction_NeverExtracts_AC10()
    {
        var busy = Row("busy", @"C:\Apps\busy.exe");
        var gone = Row("gone", @"C:\Apps\gone.exe");
        _extractor.Hold();

        _loader.Request(busy, 1.0);
        await WaitForAsync(() => _extractor.Started == 1);
        _loader.Request(gone, 1.0); // waits for the only free slot
        _loader.Cancel(gone); // scrolled away
        _extractor.Release();
        await WaitForAsync(() => _ui.PendingCount == 1);
        await Task.Delay(50, TestContext.Current.CancellationToken);

        Assert.Equal([@"C:\Apps\busy.exe"], _extractor.Calls.Select(c => c.Path));
        _ui.RunAll();
        Assert.NotNull(busy.Icon);
        Assert.Null(gone.Icon);
    }

    [Fact]
    public async Task ChangedDisplayIcon_IsExtractedAgain_AndUnchangedIsNot_AC15()
    {
        var a = Row("a", @"C:\Apps\a.exe");
        var b = Row("b", @"C:\Apps\b.exe");
        _loader.Request(a, 1.0);
        _loader.Request(b, 1.0);
        await WaitForAsync(() => _ui.PendingCount == 2);
        _ui.RunAll();
        Assert.NotNull(b.Icon);
        _system.FileSystem.AddFile(@"C:\Apps\b2.exe");
        _extractor.Returns(@"C:\Apps\b2.exe", 0, new IconData(IconFormat.Bgra32, new byte[4], 1, 1));

        b.Update(P("b", "b", icon: @"C:\Apps\b2.exe")); // a new snapshot: B changed, A did not
        _loader.Refresh(b, 1.0); // what the row binding does on IconSourceChanged
        _loader.Request(a, 1.0);
        await WaitForAsync(() => _ui.PendingCount == 1);
        _ui.RunAll();

        Assert.Equal([@"C:\Apps\a.exe", @"C:\Apps\b.exe", @"C:\Apps\b2.exe"], _extractor.Calls.Select(c => c.Path).Order(StringComparer.Ordinal));
        Assert.NotNull(b.Icon);
    }

    [Fact]
    public void AChangedIconSource_ClearsTheIconAndAnnouncesIt()
    {
        var row = Row("a", @"C:\Apps\a.exe");
        row.Icon = new System.Windows.Media.Imaging.BitmapImage();
        var announced = 0;
        row.IconSourceChanged += (_, _) => announced++;

        row.Update(P("a", "a", icon: @"C:\Apps\other.exe"));
        row.Update(P("a", "a", icon: @"C:\Apps\other.exe", size: 5)); // only the size changed

        Assert.Equal(1, announced);
        Assert.Null(row.Icon);
    }

    [Fact]
    public void IconImageFactory_BuildsFrozenImages_AndRejectsBrokenData()
    {
        var factory = new IconImageFactory();

        var image = factory.Create(new IconData(IconFormat.Bgra32, new byte[4 * 4 * 4], 4, 4));

        Assert.NotNull(image);
        Assert.True(image.IsFrozen);
        Assert.Equal(4, ((System.Windows.Media.Imaging.BitmapSource)image).PixelWidth);
        Assert.Null(factory.Create(new IconData(IconFormat.Bgra32, new byte[3], 4, 4)));
        Assert.Null(factory.Create(new IconData(IconFormat.Png, [1, 2, 3], 0, 0)));
    }
}
