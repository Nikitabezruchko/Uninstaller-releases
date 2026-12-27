using System.Xml.Linq;
using Uninstaller.Testing;

namespace Uninstaller.App.Tests.Themes;

/// <summary>F-011 AC-11, automatable part: App.xaml merges the dictionaries. Theme and accent are checked manually.</summary>
public sealed class ThemeWiringTests
{
    [Fact]
    public void App_MergesWpfUiThenFrostDictionaries()
    {
        var app = XDocument.Load(RepositoryLayout.Combine("src/Uninstaller.App/App.xaml"));

        var merged = app.Descendants()
            .Single(e => e.Name.LocalName == "ResourceDictionary.MergedDictionaries")
            .Elements()
            .Select(e => (string?)e.Attribute("Source") ?? (string?)e.Attribute("Theme") ?? e.Name.LocalName);

        Assert.Equal(
            ["Dark", "ControlsDictionary", "Themes/Tokens.Shared.xaml", "Themes/Colors.Dark.xaml", "Themes/Controls/All.xaml"],
            merged);
    }
}
