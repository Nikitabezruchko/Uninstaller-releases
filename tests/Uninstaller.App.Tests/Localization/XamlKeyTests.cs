using System.IO;
using System.Text.RegularExpressions;
using Uninstaller.Testing;

namespace Uninstaller.App.Tests.Localization;

/// <summary>A key that XAML asks for and the resources lack is shown to the user as "[Key]".</summary>
public sealed partial class XamlKeyTests
{
    [Fact]
    public void EveryLocKeyOfXaml_ExistsInTheResources()
    {
        var appRoot = RepositoryLayout.Combine("src/Uninstaller.App");
        var keys = ResourceName().Matches(File.ReadAllText(Path.Combine(appRoot, "Localization", "Strings.resx")))
            .Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        var used = Directory.EnumerateFiles(appRoot, "*.xaml", SearchOption.AllDirectories)
            .SelectMany(f => LocKey().Matches(File.ReadAllText(f)))
            .Select(m => m.Groups[1].Value)
            .Distinct()
            .ToList();

        Assert.NotEmpty(used);
        Assert.DoesNotContain(used, k => !keys.Contains(k));
    }

    [GeneratedRegex("data name=\"([^\"]+)\"")]
    private static partial Regex ResourceName();

    [GeneratedRegex(@"\{l:Loc\s+([A-Za-z0-9_.]+)\s*\}")]
    private static partial Regex LocKey();
}
