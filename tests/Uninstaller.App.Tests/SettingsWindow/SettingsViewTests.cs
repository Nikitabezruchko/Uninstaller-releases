using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Uninstaller.App.Dialogs;
using Uninstaller.App.SettingsWindow;
using Uninstaller.App.Tests.Ui;

namespace Uninstaller.App.Tests.SettingsWindow;

/// <summary>F-062: the template of the form resolves and shows the 12 settings inside the dialog card (AC-13 is checked by hand).</summary>
public sealed class SettingsViewTests
{
    private sealed class FakeSource : PresentationSource
    {
        public override Visual RootVisual { get; set; } = null!;

        public override bool IsDisposed => false;

        protected override CompositionTarget GetCompositionTargetCore() => null!;
    }

    [Fact]
    public void Form_RendersInDialogCard_EightSwitchesTwoListsTwoBoxes()
    {
        WpfApplication.Ensure();
        var rig = new SettingsRig();
        WpfHost.Run(() =>
        {
            var card = new DialogCard { DataContext = rig.NewDialog() };
            var root = WpfHost.CreateRoot();
            root.Resources.MergedDictionaries.Add(WpfHost.Load("SettingsWindow/SettingsTemplates.xaml"));
            root.Children.Add(card);
            WpfHost.Arrange(root, 800, 1200);

            Assert.Equal(480, card.ActualWidth);
            var switches = WpfHost.Descendants<ToggleButton>(card).Where(t => t.TemplatedParent is not ComboBox).ToList();
            Assert.Equal(8, switches.Count);
            var tracks = switches.Select(t => WpfHost.FindPart<Border>(t, "Track")).OfType<Border>().ToList();
            Assert.InRange(tracks.Count, 7, 8);
            Assert.All(tracks, track => Assert.Equal(tracks[0].TranslatePoint(default, card).X, track.TranslatePoint(default, card).X, 1));
            Assert.Single(WpfHost.Descendants<ComboBox>(card)); // language
            Assert.Equal(3, Assert.Single(WpfHost.Descendants<ListBox>(card)).Items.Count); // the theme: system, light, dark
            var boxes = WpfHost.Descendants<TextBox>(card).Where(t => t.TemplatedParent is not ComboBox).ToList();
            Assert.Equal(2, boxes.Count);
            Assert.All(boxes, b => Assert.Same(boxes[^1].Template, b.Template)); // the number boxes look like the folder box, not like classic Windows
            Assert.Equal(Visibility.Collapsed, ((ItemsControl)card.FindName("ButtonsHost")).Visibility); // no "Save", no "Cancel"

            var form = (SettingsFormViewModel)((SettingsDialogViewModel)card.DataContext).Body!;
            form.RetentionText = "45";
            boxes[0].RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent)); // the focus moved on
            Assert.Equal(45, rig.Current.QuarantineRetentionDays);

            form.RetentionText = "25";
            boxes[0].RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, new FakeSource(), 0, Key.Enter) { RoutedEvent = UIElement.KeyDownEvent });
            Assert.Equal(25, rig.Current.QuarantineRetentionDays);

            // The focus goes to "Browse": the folder waits, the click must not be lost.
            var browse = WpfHost.Descendants<Button>(card).First(b => ReferenceEquals(b.Command, form.BrowseCommand));
            form.FolderText = @"C:\Parent\Q2";
            FocusManager.SetFocusedElement(FocusManager.GetFocusScope(boxes[^1]), browse);
            boxes[^1].RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
            Assert.Empty(rig.GuardThreads);
        });
    }
}
