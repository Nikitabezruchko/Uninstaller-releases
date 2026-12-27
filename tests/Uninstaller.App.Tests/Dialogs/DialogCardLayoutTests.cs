using System.Windows;
using System.Windows.Controls;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.App.Tests.Ui;

namespace Uninstaller.App.Tests.Dialogs;

/// <summary>F-014 AC-11: the card measures what DESIGN.md says (resources of F-011/F-012, never shown).</summary>
public sealed class DialogCardLayoutTests
{
    [Fact]
    public void ReopeningHostAtSameSize_DisplaysDialogBodyAndButtons()
    {
        WpfHost.Run(() =>
        {
            var host = new DialogHostViewModel();
            var view = new DialogHostView { DataContext = host };
            var first = new MessageDialogViewModel(LocalizationService.Shared, DialogSeverity.Info, "First", "First body");
            host.Present(first);
            var root = WpfHost.Layout(view, 800, 600);
            var card = Assert.IsType<DialogCard>(view.FindName("Card"));
            Assert.True(card.ActualHeight > 0);

            var close = Assert.IsType<Button>(card.FindName("CloseButton"));
            close.Command.Execute(null);
            Assert.True(first.Result.IsCompletedSuccessfully);
            host.Clear(first);

            // Reproduce the final layout of the closing animation without showing a window.
            view.Visibility = Visibility.Collapsed;
            WpfHost.Arrange(root, 800, 600);
            Assert.Equal(0, view.ActualHeight);

            var text = string.Join('\n', Enumerable.Range(0, 60).Select(i => "line " + i));
            var second = new MessageDialogViewModel(LocalizationService.Shared, DialogSeverity.Info, "Second", text);
            host.Present(second);
            WpfHost.Arrange(root, 800, 600);

            Assert.Equal(Visibility.Visible, view.Visibility);
            var body = Assert.IsType<ContentControl>(card.FindName("BodyHost"));
            Assert.Same(second.Body, body.Content);
            Assert.Equal(552, card.ActualHeight);
            var scroll = Assert.IsType<ScrollViewer>(body.Parent);
            Assert.True(scroll.ScrollableHeight > 0);
            var button = Assert.Single(WpfHost.Descendants<Button>(card), b => b.DataContext is DialogButtonViewModel);
            Assert.True(button.ActualHeight > 0);
            Assert.True(button.TranslatePoint(new Point(0, button.ActualHeight), card).Y <= card.ActualHeight);
        });
    }

    [Fact]
    public void Card_Is480Wide_Radius24_ButtonsAre38WithRadius19_GroupBlockRadius14()
    {
        var m = WpfHost.Run(() =>
        {
            var dialog = new ChoiceDialogViewModel<int>(
                LocalizationService.Shared, "Title", "Message", [new(1, "A", "explained", IsPrimary: true), new(2, "B", "also")]);
            var card = new DialogCard { DataContext = dialog };
            var root = WpfHost.Layout(card, 800, 600);

            var border = WpfHost.Descendants<Border>(card).First(b => b.Name == "Card");
            var buttons = WpfHost.Descendants<Button>(card).Where(b => b.DataContext is DialogButtonViewModel).ToList();
            var group = WpfHost.Descendants<Border>(card).First(b => Equals(b.Name, "Group"));
            return new
            {
                card.ActualWidth,
                Radius = border.CornerRadius,
                Background = WpfHost.Argb(border.Background),
                ButtonHeights = buttons.Select(b => b.ActualHeight).ToList(),
                ButtonRadii = buttons.Select(b => Uninstaller.App.Controls.Frost.GetCornerRadius(b)).ToList(),
                Group = group.CornerRadius,
                Right = buttons.Max(b => b.TranslatePoint(new Point(b.ActualWidth, 0), card).X),
                CardWidth = card.ActualWidth,
                Root = root,
                CardMaxRight = card.ActualWidth,
            };
        });

        Assert.Equal(480, m.ActualWidth);
        Assert.Equal(new CornerRadius(24), m.Radius);
        Assert.Equal(WpfHost.Argb(WpfHost.Load("Themes/Colors.Dark.xaml")["Brush.Modal"] as System.Windows.Media.Brush), m.Background);
        Assert.Equal(3, m.ButtonHeights.Count);
        Assert.All(m.ButtonHeights, h => Assert.Equal(38, h));
        Assert.All(m.ButtonRadii, r => Assert.Equal(new CornerRadius(19), r));
        Assert.Equal(new CornerRadius(14), m.Group);
        Assert.True(m.Right <= m.CardWidth - 20, "the buttons are aligned to the right padding edge");
    }

    /// <summary>The three answers of "running applications" do not fit in one line: the wrapped line is spaced and right-aligned too.</summary>
    [Theory]
    [InlineData("Закрыть перечисленные", "Продолжить без закрытия", "Отмена")]
    [InlineData("Close the listed applications", "Continue without closing them", "Cancel")]
    public void ButtonsThatWrap_HaveASpaceBetweenTheLines_AndEveryLineIsRightAligned(string go, string skip, string cancel)
    {
        var bounds = WpfHost.Run(() =>
        {
            var dialog = new ChoiceDialogViewModel<int>(
                LocalizationService.Shared, "Title", "Message", [new(1, go, "", IsPrimary: true), new(2, skip, ""), new(3, cancel, "")]);
            var card = new DialogCard { DataContext = dialog };
            WpfHost.Layout(card, 800, 600);
            return WpfHost.Descendants<Button>(card).Where(b => b.DataContext is DialogButtonViewModel)
                .Select(b => new Rect(b.TranslatePoint(default, card), new Size(b.ActualWidth, b.ActualHeight))).ToList();
        });

        var lines = bounds.GroupBy(r => r.Top).OrderBy(l => l.Key).ToList();
        Assert.True(lines.Count > 1, "the case needs buttons that do not fit in one line");
        for (var i = 1; i < lines.Count; i++)
        {
            Assert.Equal(8, lines[i].Key - lines[i - 1].Max(r => r.Bottom), 1);
        }

        var right = bounds.Max(r => r.Right);
        Assert.All(lines, l => Assert.Equal(right, l.Max(r => r.Right), 1));
    }

    [Fact]
    public void LongBody_IsScrolled_TitleAndButtonsStayVisible_WhenTheCardIsLimitedInHeight()
    {
        var (buttonBottom, cardHeight) = WpfHost.Run(() =>
        {
            var text = string.Join('\n', Enumerable.Range(0, 60).Select(i => "line " + i));
            var card = new DialogCard { DataContext = new MessageDialogViewModel(LocalizationService.Shared, DialogSeverity.Info, "Title", text), MaxHeight = 300 };
            WpfHost.Layout(card, 800, 600);
            var button = WpfHost.Descendants<Button>(card).First(b => b.DataContext is DialogButtonViewModel);
            return (button.TranslatePoint(new Point(0, button.ActualHeight), card).Y, card.ActualHeight);
        });

        Assert.Equal(300, cardHeight);
        Assert.True(buttonBottom <= 300);
    }
}
