using System.IO;
using Uninstaller.Testing;

namespace Uninstaller.App.Tests.Themes;

/// <summary>F-011 AC-9 and F-012 AC-14: no color literals outside Themes/.</summary>
public sealed class XamlColorLiteralTests
{
    [Fact]
    public void AppXamlOutsideThemes_HasNoColorLiterals()
    {
        var project = RepositoryLayout.Combine("src/Uninstaller.App");
        var files = Directory.EnumerateFiles(project, "*.xaml", SearchOption.AllDirectories)
            .Where(path => Path.GetRelativePath(project, path).Split(Path.DirectorySeparatorChar)[0] is not ("Themes" or "bin" or "obj"))
            .ToList();

        var violations = files
            .SelectMany(path => XamlColorLiterals.Find(File.ReadAllText(path))
                .Select(v => $"{path}({v.Line}): {v.Fragment}"))
            .ToList();

        Assert.NotEmpty(files);
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Theory]
    [InlineData("<Grid Background=\"#FF0000\" />")]
    [InlineData("<Grid Background=\"sc#1,1,0,0\" />")]
    [InlineData("<Grid Background=\"Red\" />")]
    [InlineData("<TextBlock Foreground=\"{StaticResource Brush.Text}\" />")]
    [InlineData("<Border BorderBrush=\"{StaticResource ResourceKey=Gradient.Accent}\" />")]
    [InlineData("<Setter Property=\"TextElement.Foreground\" Value=\"White\" />")]
    [InlineData("<Color>Black</Color>")]
    [InlineData("<StaticResource ResourceKey=\"Effect.GoShadow\" />")]
    public void Check_ReportsViolationWithItsLine(string sample)
    {
        var violation = Assert.Single(XamlColorLiterals.Find($"<Root>\n{sample}\n</Root>"));

        Assert.Equal(2, violation.Line);
    }

    [Theory]
    [InlineData("<Grid Background=\"Transparent\" />")]
    [InlineData("<TextBlock Foreground=\"{DynamicResource Brush.Text}\" Text=\"Red\" />")]
    [InlineData("<TextBlock Style=\"{StaticResource Text.Body}\" />")]
    [InlineData("<Setter Property=\"Content\" Value=\"Blue\" />")]
    public void Check_AcceptsAllowedMarkup(string sample) =>
        Assert.Empty(XamlColorLiterals.Find($"<Root>{sample}</Root>"));
}
