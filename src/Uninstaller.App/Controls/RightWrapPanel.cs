using System.Windows;
using System.Windows.Controls;

namespace Uninstaller.App.Controls;

/// <summary>A wrap panel whose every line is aligned to the right, with <see cref="LineSpacing"/> between the lines (the buttons of a
/// dialog that do not fit in one line). A <see cref="WrapPanel"/> starts a wrapped line at the left, right under the one above.</summary>
public sealed class RightWrapPanel : Panel
{
    public double LineSpacing { get; set; } = 8;

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        }

        var lines = Lines(availableSize.Width);
        return new Size(lines.Count == 0 ? 0 : lines.Max(l => l.Width),
            lines.Sum(l => l.Height) + (LineSpacing * Math.Max(0, lines.Count - 1)));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var y = 0.0;
        foreach (var (children, width, height) in Lines(finalSize.Width))
        {
            var x = finalSize.Width - width;
            foreach (var child in children)
            {
                child.Arrange(new Rect(x, y, child.DesiredSize.Width, height));
                x += child.DesiredSize.Width;
            }

            y += height + LineSpacing;
        }

        return finalSize;
    }

    private List<(List<UIElement> Children, double Width, double Height)> Lines(double limit)
    {
        var lines = new List<(List<UIElement> Children, double Width, double Height)>();
        foreach (UIElement child in InternalChildren)
        {
            var size = child.DesiredSize;
            // A hair of tolerance: the arrange width is the sum of the same numbers.
            if (lines.Count > 0 && lines[^1].Width + size.Width <= limit + 0.01)
            {
                var (children, width, height) = lines[^1];
                children.Add(child);
                lines[^1] = (children, width + size.Width, Math.Max(height, size.Height));
            }
            else
            {
                lines.Add(([child], size.Width, size.Height));
            }
        }

        return lines;
    }
}
