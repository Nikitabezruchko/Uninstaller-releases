using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Uninstaller.App.Tests.Themes;

/// <summary>What ships with the application: every library has its license, and nothing lies there unused.</summary>
public sealed partial class UnusedAssetTests
{
    private static readonly string Sources = Path.Combine(
        typeof(UnusedAssetTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "Uninstaller.RepositoryRoot").Value!, "src");

    [Fact]
    public void EveryShippedPackage_IsInTheLicenseNotices()
    {
        var notices = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.txt"));
        var packages = SourceFiles("*.csproj").SelectMany(f => XDocument.Load(f).Descendants("PackageReference"))
            .Where(p => p.Attribute("PrivateAssets")?.Value != "all")
            .Select(p => p.Attribute("Include")!.Value)
            .ToList();

        Assert.NotEmpty(packages);
        Assert.All(packages, package => Assert.Contains(package, notices, StringComparison.Ordinal));
    }

    /// <summary>A key counts as used when a markup or code file of the application other than the component gallery names it. Two exceptions: the
    /// brushes of the tiles are there only because colors and brushes come in pairs (the code takes the colors), and one key replaces a brush of WPF-UI.</summary>
    [Fact]
    public void EveryThemeResource_IsUsedByTheApplication()
    {
        var gallery = Path.Combine(Sources, "Uninstaller.App", "Gallery");
        var files = SourceFiles("*.xaml").Concat(SourceFiles("*.cs")).Where(f => !f.StartsWith(gallery, StringComparison.Ordinal))
            .Select(f => (Path: f, Text: File.ReadAllText(f))).ToList();
        var used = files.SelectMany(f => Reference().Matches(Declaration().Replace(f.Text, string.Empty))).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);
        var declared = files.Where(f => f.Path.Contains(@"\Themes\", StringComparison.Ordinal))
            .SelectMany(f => Declaration().Matches(f.Text)).Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).ToList();

        var unused = declared.Where(key => !used.Contains(key) && !key.StartsWith("Brush.Tile", StringComparison.Ordinal) && key != "CheckBoxCheckGlyphForeground")
            .ToList();

        Assert.True(declared.Count > 100, "the theme files are read");
        Assert.Empty(unused);
    }

    private static IEnumerable<string> SourceFiles(string pattern) => Directory.EnumerateFiles(Sources, pattern, SearchOption.AllDirectories)
        .Where(f => !f.Contains(@"\obj\", StringComparison.Ordinal) && !f.Contains(@"\bin\", StringComparison.Ordinal));

    [GeneratedRegex("x:Key=\"([^\"{]+)\"")]
    private static partial Regex Declaration();

    [GeneratedRegex(@"[A-Za-z][\w.]*\w")]
    private static partial Regex Reference();
}
