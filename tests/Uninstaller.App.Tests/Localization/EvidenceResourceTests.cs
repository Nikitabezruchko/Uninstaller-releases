using Uninstaller.Core.Findings;

namespace Uninstaller.App.Tests.Localization;

/// <summary>P-12: every evidence code has a non-empty UI text "Evidence.&lt;Kind&gt;" in English and Russian.</summary>
public sealed class EvidenceResourceTests
{
    [Fact]
    public void EveryEvidenceKind_HasTextInBothLanguages()
    {
        var en = ResourceParityTests.Load("src/Uninstaller.App/Localization/Strings.resx");
        var ru = ResourceParityTests.Load("src/Uninstaller.App/Localization/Strings.ru.resx");

        var missing = Enum.GetValues<EvidenceKind>()
            .Select(k => $"Evidence.{k}")
            .Where(key => string.IsNullOrWhiteSpace(en.GetValueOrDefault(key)) || string.IsNullOrWhiteSpace(ru.GetValueOrDefault(key)))
            .ToList();

        Assert.Empty(missing);
    }

    /// <summary>F-071 AC-12: the warning of the "Saves" group and the OneDrive mark exist in both languages.</summary>
    [Theory]
    [InlineData("Results.Saves.Warning")]
    [InlineData("Results.Saves.OneDrive")]
    public void SavesStrings_HaveTextInBothLanguages(string key)
    {
        var en = ResourceParityTests.Load("src/Uninstaller.App/Localization/Strings.resx");
        var ru = ResourceParityTests.Load("src/Uninstaller.App/Localization/Strings.ru.resx");

        Assert.False(string.IsNullOrWhiteSpace(en.GetValueOrDefault(key)));
        Assert.False(string.IsNullOrWhiteSpace(ru.GetValueOrDefault(key)));
    }
}
