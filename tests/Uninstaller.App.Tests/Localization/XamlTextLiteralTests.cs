using System.IO;
using System.Xml;
using System.Xml.Linq;
using Uninstaller.Testing;

namespace Uninstaller.App.Tests.Localization;

/// <summary>
/// F-006 FR-13 (c), AC-11: no string literals in text attributes of App XAML. Themes/ and Localization/ are excluded by the
/// spec; Gallery/ (Debug-only developer tool) — by the design (deviation from FR-13(c), P-02 design §7).
/// </summary>
public sealed class XamlTextLiteralTests
{
    private static readonly HashSet<string> TextProperties = new(StringComparer.Ordinal)
    {
        "Text", "Content", "ToolTip", "Title", "Header", "PlaceholderText",
    };

    private static readonly string[] ExcludedFolders = ["Themes", "Localization", "Gallery", "bin", "obj"];

    [Fact]
    public void AppXaml_NoTextLiterals_AC11()
    {
        var appRoot = RepositoryLayout.Combine("src/Uninstaller.App");
        var files = Directory.EnumerateFiles(appRoot, "*.xaml", SearchOption.AllDirectories)
            .Where(f => !ExcludedFolders.Contains(Path.GetRelativePath(appRoot, f).Split(Path.DirectorySeparatorChar)[0], StringComparer.OrdinalIgnoreCase))
            .ToList();

        var violations = files.SelectMany(f => Violations(Path.GetRelativePath(appRoot, f), File.ReadAllText(f))).ToList();

        Assert.NotEmpty(files);
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void SelfTest_LiteralFound_WithFileAndLine_BindingsAndPunctuationAllowed()
    {
        const string xaml = """
            <UserControl xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:l="clr-namespace:Uninstaller.App.Localization">
              <StackPanel>
                <TextBlock Text="{l:Loc Some.Key}" />
                <TextBlock Text="·" />
                <TextBlock Text="12:30" />
                <TextBlock Text="Hello" />
                <Button Content="{}{0} literal" ToolTip="{Binding Tip}" />
                <ContentControl>
                  <ContentControl.Style>
                    <Style TargetType="ContentControl">
                      <Setter Property="Content" Value="Setter text" />
                      <Setter Property="Margin" Value="Not text" />
                    </Style>
                  </ContentControl.Style>
                </ContentControl>
              </StackPanel>
            </UserControl>
            """;

        var violations = Violations(@"Views\Sample.xaml", xaml);

        Assert.Equal(3, violations.Count);
        Assert.Contains(@"Views\Sample.xaml:7: Text=""Hello""", violations);
        Assert.Contains(violations, v => v.StartsWith(@"Views\Sample.xaml:8: Content=", StringComparison.Ordinal));
        Assert.Contains(@"Views\Sample.xaml:12: Setter Content=""Setter text""", violations);
    }

    private static List<string> Violations(string file, string xaml)
    {
        var document = XDocument.Parse(xaml, LoadOptions.SetLineInfo);
        var violations = new List<string>();
        foreach (var element in document.Descendants())
        {
            var line = ((IXmlLineInfo)element).LineNumber;
            if (element.Name.LocalName == "Setter")
            {
                var property = (string?)element.Attribute("Property");
                var value = (string?)element.Attribute("Value");
                if (property is not null && value is not null && TextProperties.Contains(LocalName(property)) && IsTextLiteral(value))
                {
                    violations.Add($"{file}:{line}: Setter {LocalName(property)}=\"{value}\"");
                }

                continue;
            }

            foreach (var attribute in element.Attributes().Where(a => !a.IsNamespaceDeclaration))
            {
                var name = LocalName(attribute.Name.LocalName);
                if (TextProperties.Contains(name) && IsTextLiteral(attribute.Value))
                {
                    violations.Add($"{file}:{((IXmlLineInfo)attribute).LineNumber}: {name}=\"{attribute.Value}\"");
                }
            }
        }

        return violations;
    }

    /// <summary>A markup extension ("{...}", but not the "{}" escape) is not a literal; neither is text without letters.</summary>
    private static bool IsTextLiteral(string value)
    {
        if (value.StartsWith('{') && !value.StartsWith("{}", StringComparison.Ordinal))
        {
            return false;
        }

        return value.Any(char.IsLetter);
    }

    private static string LocalName(string name) => name[(name.LastIndexOf('.') + 1)..];
}
