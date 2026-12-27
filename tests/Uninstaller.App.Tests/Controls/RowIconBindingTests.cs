using System.Windows;
using System.Windows.Controls;
using Uninstaller.App.Controls;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Programs;
using Uninstaller.App.Services;
using Uninstaller.App.Tests.Localization;
using Uninstaller.App.Tests.Ui;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs.Icons;
using Uninstaller.Core.Settings;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;
using static Uninstaller.App.Tests.Screens.Programs.ProgramTestData;

namespace Uninstaller.App.Tests.Controls;

/// <summary>F-021 FR-4, AC-10: a list row on screen gets the icon of the program it shows now, whatever happened to its container before.</summary>
[Collection(CultureCollection.Name)]
public sealed class RowIconBindingTests : IDisposable
{
    private readonly CultureScope _culture = new();
    private readonly FakeSystem _system = FakeSystem.CreateDefault("u");
    private readonly FakeIconExtractor _extractor = new();
    private readonly ManualDispatcher _ui = new();
    private readonly LocalizationService _l = Localizer(AppLanguage.En);
    private readonly ProgramIconLoader? _before = ProgramIconLoader.Current;

    public RowIconBindingTests() => ProgramIconLoader.Current = new ProgramIconLoader(
        new ProgramIconService(new IconSourceResolver(new PathNormalizer(_system.Environment, _system.FileSystem), _system.Environment, _system.FileSystem),
            _extractor, new ListLogger<ProgramIconService>(), parallelism: 1),
        new IconImageFactory(), _ui, new ListLogger<ProgramIconLoader>());

    public void Dispose()
    {
        ProgramIconLoader.Current = _before;
        _culture.Dispose();
    }

    private ProgramRowViewModel Row(string name)
    {
        var path = $@"C:\Apps\{name}.exe";
        _system.FileSystem.AddFile(path);
        _extractor.Returns(path, 0, new IconData(IconFormat.Bgra32, new byte[4], 1, 1));
        return new ProgramRowViewModel(P(name, name, icon: path), _l);
    }

    /// <summary>An element in a window that is off the screen and never takes the focus: only such an element is "loaded".</summary>
    private static void InWindow(Action<Border, Window> test) => WpfHost.Run(() =>
    {
        var element = new Border();
        var window = new Window { Width = 100, Height = 100, ShowInTaskbar = false, Content = element };
        QuietWindow.Apply(window);
        window.Show();
        try
        {
            WpfHost.Pump();
            Assert.True(element.IsLoaded);
            test(element, window);
        }
        finally
        {
            window.Close();
        }
    });

    private void Until(Func<bool> condition)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), "Timed out waiting for the condition.");
            Thread.Sleep(5);
            _ui.RunAll();
        }
    }

    [Fact]
    public void ARowOnScreen_GetsItsIcon_AndTheNextRowOfTheSameContainerGetsItsOwn() => InWindow((element, _) =>
    {
        var (first, second) = (Row("first"), Row("second"));
        element.DataContext = first;
        RowIconBinding.Set(element, true);
        Until(() => first.Icon is not null);

        element.DataContext = second; // the list gives the container to another row while scrolling
        Until(() => second.Icon is not null);

        first.Update(P("first", "first", icon: Icon("changed")));
        WpfHost.Pump();
        Assert.DoesNotContain(_extractor.Calls, c => c.Path == Icon("changed")); // the first row is off the screen: nobody asks for its icon
        second.Update(P("second", "second", icon: Icon("changed")));
        Until(() => second.Icon is not null);
        Assert.Contains(_extractor.Calls, c => c.Path == Icon("changed"));
    });

    private string Icon(string name)
    {
        var path = $@"C:\Apps\{name}.exe";
        if (!_system.FileSystem.Exists(path))
        {
            _system.FileSystem.AddFile(path);
            _extractor.Returns(path, 0, new IconData(IconFormat.Bgra32, new byte[4], 1, 1));
        }

        return path;
    }

    [Fact]
    public void ARowThatLeftTheScreen_IsNotLoadedAnyMore_AndIsWhenItComesBack() => InWindow((element, window) =>
    {
        var row = Row("first");
        _extractor.Hold();
        element.DataContext = row;
        RowIconBinding.Set(element, true);
        Until(() => _extractor.Started == 1);

        window.Content = null; // scrolled away before the icon was ready
        WpfHost.Pump();
        _extractor.Release();
        Thread.Sleep(50);
        _ui.RunAll();
        Assert.Null(row.Icon);

        window.Content = element;
        WpfHost.Pump();
        Until(() => row.Icon is not null);
    });

    [Fact]
    public void SwitchedOff_NothingIsAsked() => InWindow((element, _) =>
    {
        RowIconBinding.Set(element, true);
        element.DataContext = "a row of another kind";
        RowIconBinding.Set(element, false);
        element.DataContext = Row("first");
        WpfHost.Pump();

        Assert.Empty(_extractor.Calls);
    });
}
