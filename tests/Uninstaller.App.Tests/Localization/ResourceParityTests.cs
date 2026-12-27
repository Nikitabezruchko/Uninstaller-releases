using System.IO;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Uninstaller.Core;
using Uninstaller.Testing;

namespace Uninstaller.App.Tests.Localization;

/// <summary>F-006 FR-13 (a), (b), (d) and AC-10, AC-12, AC-14: the resource files of the repository.</summary>
public sealed partial class ResourceParityTests
{
    private const string English = "src/Uninstaller.App/Localization/Strings.resx";
    private const string Russian = "src/Uninstaller.App/Localization/Strings.ru.resx";

    [Theory]
    [InlineData("ru")]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("fr")]
    [InlineData("uk")]
    public void EveryLanguage_SameKeysAndPlaceholdersAsEnglish_AC10(string language)
    {
        var violations = Violations(Load(English), Load($"src/Uninstaller.App/Localization/Strings.{language}.resx"));

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void SelfTest_KeyInOneFileOnly_AndPlaceholderMismatch_NamedInMessage()
    {
        var en = new Dictionary<string, string> { ["A"] = "x", ["Only.En"] = "y", ["T"] = "{0} of {1}" };
        var ru = new Dictionary<string, string> { ["A"] = "х", ["Only.Ru"] = "у", ["T"] = "{0}" };

        var violations = Violations(en, ru);

        Assert.Contains(violations, v => v.Contains("Only.En", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.Contains("Only.Ru", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.Contains("'T'", StringComparison.Ordinal));
        Assert.Equal(3, violations.Count);
    }

    [Fact]
    public void EveryDisplayEnumValue_HasKeyInBothLanguages_AC12()
    {
        var en = Load(English);
        var ru = Load(Russian);
        var enums = typeof(DisplayEnumAttribute).Assembly.GetTypes()
            .Where(t => t.IsEnum && t.IsDefined(typeof(DisplayEnumAttribute), inherit: false))
            .ToList();

        var missing = enums
            .SelectMany(t => Enum.GetNames(t).Select(n => $"Enum.{t.Name}.{n}"))
            .Where(key => !en.ContainsKey(key) || !ru.ContainsKey(key))
            .ToList();

        Assert.True(missing.Count == 0, "Missing keys: " + string.Join(", ", missing));
    }

    [Fact]
    public void Core_HasNoUiStringResources_AC14()
    {
        var core = typeof(DisplayEnumAttribute).Assembly;

        Assert.DoesNotContain(core.GetManifestResourceNames(), n => n.EndsWith(".resources", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(Directory.EnumerateFiles(RepositoryLayout.Combine("src/Uninstaller.Core"), "*.resx", SearchOption.AllDirectories));
    }

    internal static Dictionary<string, string> Load(string relativePath) =>
        XDocument.Load(RepositoryLayout.Combine(relativePath)).Root!.Elements("data")
            .ToDictionary(d => (string)d.Attribute("name")!, d => (string?)d.Element("value") ?? string.Empty, StringComparer.Ordinal);

    private static List<string> Violations(IReadOnlyDictionary<string, string> en, IReadOnlyDictionary<string, string> ru)
    {
        var violations = new List<string>();
        violations.AddRange(en.Keys.Except(ru.Keys).Select(k => $"Key '{k}' is only in the English resources."));
        violations.AddRange(ru.Keys.Except(en.Keys).Select(k => $"Key '{k}' is only in the translation."));
        foreach (var key in en.Keys.Intersect(ru.Keys))
        {
            var enPlaceholders = Placeholders(en[key]);
            var ruPlaceholders = Placeholders(ru[key]);
            if (!enPlaceholders.SetEquals(ruPlaceholders))
            {
                violations.Add($"Key '{key}': placeholders {{{string.Join(",", enPlaceholders.Order())}}} (en) vs {{{string.Join(",", ruPlaceholders.Order())}}} (translation).");
            }
        }

        return violations;
    }

    private static HashSet<int> Placeholders(string template) =>
        [.. PlaceholderPattern().Matches(template).Where(m => m.Groups[1].Success).Select(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))];

    [GeneratedRegex(@"\{\{|\}\}|\{(\d+)[^}]*\}")]
    private static partial Regex PlaceholderPattern();
}
