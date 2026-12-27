using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Xml;
using System.Xml.Linq;

namespace Uninstaller.App.Tests.Themes;

/// <summary>
/// F-011 FR-9: finds color literals and static color references in XAML. Applied to every App .xaml outside Themes/.
/// </summary>
internal static partial class XamlColorLiterals
{
    private static readonly HashSet<string> NamedColors = typeof(Colors)
        .GetProperties(BindingFlags.Public | BindingFlags.Static)
        .Select(p => p.Name)
        .Where(name => name != nameof(Colors.Transparent))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<(int Line, string Fragment)> Find(string xaml)
    {
        var found = new List<(int, string)>();
        var document = XDocument.Parse(xaml, LoadOptions.SetLineInfo);

        foreach (var element in document.Descendants())
        {
            foreach (var attribute in element.Attributes().Where(a => !a.IsNamespaceDeclaration))
            {
                var value = attribute.Value;
                var property = element.Name.LocalName == "Setter" && attribute.Name.LocalName == "Value"
                    ? (string?)element.Attribute("Property") ?? string.Empty
                    : attribute.Name.LocalName;

                if (HexColor().IsMatch(value) || StaticColorReference().IsMatch(value) || IsNamedColor(property, value))
                {
                    found.Add((LineOf(attribute), $"{attribute.Name.LocalName}=\"{value}\""));
                }
            }

            var text = string.Concat(element.Nodes().OfType<XText>().Select(t => t.Value)).Trim();
            var isColorContent = element.Name.LocalName is "Color" or "SolidColorBrush" && NamedColors.Contains(text);
            if (HexColor().IsMatch(text) || isColorContent)
            {
                found.Add((LineOf(element), $"<{element.Name.LocalName}>{text}"));
            }

            var key = (string?)element.Attribute("ResourceKey");
            if (element.Name.LocalName == "StaticResource" && key is not null && ColorKey().IsMatch(key))
            {
                found.Add((LineOf(element), $"<StaticResource ResourceKey=\"{key}\""));
            }
        }

        return found;
    }

    private static bool IsNamedColor(string property, string value)
    {
        var name = property[(property.LastIndexOf('.') + 1)..];
        var isColorProperty = name.EndsWith("Brush", StringComparison.Ordinal)
            || name.EndsWith("Color", StringComparison.Ordinal)
            || name is "Background" or "Foreground" or "Fill" or "Stroke";
        return isColorProperty && NamedColors.Contains(value.Trim());
    }

    private static int LineOf(IXmlLineInfo node) => node.LineNumber;

    [GeneratedRegex(@"sc#|(?<![\w&])#([0-9A-Fa-f]{8}|[0-9A-Fa-f]{6}|[0-9A-Fa-f]{3,4})\b")]
    private static partial Regex HexColor();

    [GeneratedRegex(@"\{\s*StaticResource\s+(ResourceKey\s*=\s*)?(Color|Brush|Gradient|Effect)\.")]
    private static partial Regex StaticColorReference();

    [GeneratedRegex(@"^(Color|Brush|Gradient|Effect)\.")]
    private static partial Regex ColorKey();
}
