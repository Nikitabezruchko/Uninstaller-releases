using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;

namespace Uninstaller.Core.Tests.Qa;

/// <summary>M-1 QA: P-04 safety-1 T-1 (attacking names through Assess in a standard location).</summary>
public sealed class QaM1NameTokenTests
{
    [Theory]
    [InlineData("Update Manager Pro", "Foo Software", "Update")]
    [InlineData("Game Launcher", "Zed Studio", "Game")]
    [InlineData("App Tools Suite", "Zed Studio", "App")]
    [InlineData("App Tools Suite", "Zed Studio", "Tools")]
    [InlineData("Go Tools", "Zed Studio", "Go")]
    [InlineData("Go", "Zed Studio", "Go")]
    [InlineData("R", "R Core Team", "R")]
    [InlineData("Qt 6 Framework", "The Qt Company", "Qt")]
    [InlineData("S.A.M.", "Sam Corp", "SAM")]
    [InlineData("Qt 6", "The Qt Company", "Qt6")]
    [InlineData("X - Y", "Zed Studio", "XY")]
    [InlineData("Microsoft Edge", "Microsoft Corporation", "Microsoft")]
    [InlineData("Microsoft Edge", "Microsoft Corporation", "Edge")]
    [InlineData("Microsoft Edge", "Microsoft Corporation", "Windows")]
    [InlineData("Google Chrome", "Google LLC", "Google")]
    [InlineData("Epic Games Launcher", "Epic Games, Inc.", "Epic Online Services")]
    [InlineData("Epic Games Launcher", "Epic Games, Inc.", "Epic")]
    [InlineData("Discord", "Discord Inc.", "")]
    [InlineData("Discord", "Discord Inc.", " ")]
    [InlineData("Discord", "Discord Inc.", "Inc")]
    public void AttackingFolderName_NeverMediumOrHigh_InStandardLocation(string program, string publisher, string folder)
    {
        var profile = NameProfile.Create(program, publisher, []);

        var assessment = profile.Assess(folder, NameSubject.Directory, isStandardLocation: true);

        Assert.True(assessment is null || assessment.Value.Confidence <= Confidence.Low,
            $"'{folder}' vs '{program}' gave {assessment?.Confidence} ({assessment?.EvidenceKind})");
    }

    [Theory]
    [InlineData("PC Manager", "Microsoft Corporation", "PC Manager")]
    [InlineData("Discord", "Discord Inc.", "Discord")]
    [InlineData("My Program 2", "Zed Studio", "My Program 2")]
    public void ExactFullName_InStandardLocation_IsMedium(string program, string publisher, string folder)
    {
        var assessment = NameProfile.Create(program, publisher, []).Assess(folder, NameSubject.Directory, true);

        Assert.NotNull(assessment);
        Assert.Equal(Confidence.Medium, assessment.Value.Confidence);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("   ", "\t")]
    [InlineData("\u0000", "\u0000")]
    public void DegenerateProfile_NeverThrows_AndNeverGivesMedium(string? name, string? publisher)
    {
        var profile = NameProfile.Create(name, publisher, [null, "", "x"]);

        foreach (var folder in new[] { "", "Program Files", "Windows", "Common Files", "x", "Discord" })
        {
            var assessment = profile.Assess(folder, NameSubject.Directory, true);
            Assert.True(assessment is null || assessment.Value.Confidence <= Confidence.Low, folder);
        }
    }

    [Fact]
    public void LongAndUnicodeNames_DoNotThrow()
    {
        var longName = string.Concat(Enumerable.Repeat("Программа ", 400));
        var profile = NameProfile.Create(longName, "Издатель é中文 LLC", []);

        _ = profile.Assess(longName, NameSubject.Directory, true);
        _ = profile.Assess("Издатель", NameSubject.Directory, true);
        _ = profile.Assess("😀", NameSubject.File, false);
        _ = profile.Assess("\ud800", NameSubject.File, false); // lone surrogate
    }
}
