using System.Globalization;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;

namespace Uninstaller.Core.Tests.Anchors;

/// <summary>F-010 FR-7, FR-10 (S-07): matching one name.</summary>
public sealed class NameMatchTests
{
    /// <summary>AC-5, AC-7, AC-8, AC-9 and edge cases.</summary>
    [Theory]
    [InlineData("Best Game Launcher Tools", "Game Tools", NameSubject.Directory, NameMatchKind.None)]   // AC-5
    [InlineData("Discord", "discord-rpc.dll", NameSubject.File, NameMatchKind.Token)]                 // AC-7
    [InlineData("Discord", "discord_game_sdk.dll", NameSubject.File, NameMatchKind.Token)]
    [InlineData("Discord", "Discord", NameSubject.Directory, NameMatchKind.ExactProgramName)]
    [InlineData("Discord", "DISCORD", NameSubject.RegistryKey, NameMatchKind.ExactProgramName)]
    [InlineData("Discord", "DiscordPTB", NameSubject.Directory, NameMatchKind.None)]
    [InlineData("Discord", "mydiscord", NameSubject.Directory, NameMatchKind.None)]
    [InlineData("Discord", "discordia", NameSubject.Directory, NameMatchKind.None)]
    [InlineData("Discord", "Discord.exe", NameSubject.File, NameMatchKind.ExactProgramName)]          // AC-8
    [InlineData("Discord", "Discord.old", NameSubject.Directory, NameMatchKind.Token)]
    [InlineData("OBS Studio", "OBSStudio", NameSubject.RegistryKey, NameMatchKind.ExactProgramName)]  // AC-9
    [InlineData("OBS Studio", "obs  studio", NameSubject.Directory, NameMatchKind.ExactProgramName)]
    [InlineData("7-Zip", "7Zip", NameSubject.RegistryKey, NameMatchKind.ExactProgramName)]
    [InlineData("Notepad++", "Notepad++", NameSubject.Directory, NameMatchKind.ExactProgramName)]
    [InlineData("Notepad++", "Notepad", NameSubject.Directory, NameMatchKind.Token)]
    [InlineData("腾讯QQ", "腾讯QQ", NameSubject.Directory, NameMatchKind.ExactProgramName)]
    [InlineData("!!!", "!!!", NameSubject.Directory, NameMatchKind.None)]
    [InlineData("Discord", "", NameSubject.Directory, NameMatchKind.None)]
    [InlineData("Discord", null, NameSubject.File, NameMatchKind.None)]
    public void Match_Kind(string program, string? name, NameSubject subject, NameMatchKind expected)
    {
        var profile = NameProfile.Create(program, null, []);

        Assert.Equal(expected, profile.Match(name, subject).Kind);
    }

    /// <summary>
    /// AC-11 (FR-7): diacritics are not folded — program "Café Studio" (no publisher), folder "Cafe Studio" → no match.
    /// </summary>
    [Fact]
    public void Diacritics_AreNotFolded()
    {
        var profile = NameProfile.Create("Café Studio", null, []);

        Assert.Equal(NameMatchKind.None, profile.Match("Cafe Studio", NameSubject.Directory).Kind);
        Assert.Equal(NameMatchKind.ExactProgramName, profile.Match("CAFÉ STUDIO", NameSubject.Directory).Kind);
    }

    /// <summary>
    /// S-07 / FR-3 (safety S1-1): the separator-free form counts only with ≥ 4 runes — "S.A.M." must not make "SAM" an exact name
    /// (Medium → selected by default). Regression: "OBSStudio", "7Zip" stay exact.
    /// </summary>
    [Theory]
    [InlineData("S.A.M.", "SAM", false)]
    [InlineData("Qt 6", "Qt6", false)]
    [InlineData("X - Y", "XY", false)]
    [InlineData("OBS Studio", "OBSStudio", true)]
    [InlineData("7-Zip", "7Zip", true)]
    public void CompactForm_CountsOnlyFromFourRunes(string program, string name, bool exact)
    {
        var profile = NameProfile.Create(program, null, []);

        var assessment = profile.Assess(name, NameSubject.Directory, isStandardLocation: true);

        Assert.Equal(exact, assessment?.Match.Kind == NameMatchKind.ExactProgramName);
        Assert.Equal(exact, assessment?.Confidence == Confidence.Medium);
    }

    /// <summary>S1-1 for the publisher: a non-common "X Y Z" does not make the key "XYZ" an exact publisher name.</summary>
    [Fact]
    public void CompactPublisher_ShorterThanFour_IsNotExact()
    {
        var profile = NameProfile.Create("Backup Pro", "X Y Z", []);

        Assert.NotEqual(NameMatchKind.ExactPublisherName, profile.Match("XYZ", NameSubject.RegistryKey).Kind);
        Assert.Null(profile.Assess("XYZ", NameSubject.RegistryKey, isStandardLocation: true));
    }

    /// <summary>Accepted FR-3 deviation: "PC Manager" is exact only as a whole name; its parts give nothing.</summary>
    [Fact]
    public void ShortWordPlusStopWord_ExactOnlyAsWhole()
    {
        var profile = NameProfile.Create("PC Manager", null, []);

        Assert.Equal(NameMatchKind.ExactProgramName, profile.Match("pc manager", NameSubject.Directory).Kind);
        Assert.Equal(NameMatchKind.None, profile.Match("PC", NameSubject.Directory).Kind);
        Assert.Equal(NameMatchKind.None, profile.Match("Manager", NameSubject.Directory).Kind);
    }

    [Fact]
    public void ExactPublisher_AndPublisherTokens()
    {
        var profile = NameProfile.Create("Backup Pro", "Contoso Ltd", []);

        Assert.Equal(NameMatchKind.ExactPublisherName, profile.Match("contoso", NameSubject.Directory).Kind);
        Assert.Equal(NameMatchKind.Token, profile.Match("Contoso Shared", NameSubject.Directory).Kind);
    }

    /// <summary>Edge case: a token repeated in the name is reported once; 1 000-char names are fine.</summary>
    [Fact]
    public void RepeatedToken_ReportedOnce_LongNameHandled()
    {
        var profile = NameProfile.Create("Discord", null, []);

        var match = profile.Match("discord-Discord_DISCORD.log", NameSubject.File);
        Assert.Equal(NameMatchKind.Token, match.Kind);
        Assert.Equal(["Discord"], match.MatchedTokens);

        var longName = string.Concat(Enumerable.Repeat("x-", 495)) + "discord.dat";
        Assert.Equal(NameMatchKind.Token, profile.Match(longName, NameSubject.File).Kind);
        Assert.Equal(NameMatchKind.None, profile.Match(new string('d', 1000), NameSubject.Directory).Kind);
    }

    /// <summary>AC-10: ordinal ignore case does not depend on the current culture (Turkish dotted/dotless i).</summary>
    [Fact]
    public void IsCultureIndependent()
    {
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
            var profile = NameProfile.Create("Imgui Editor", null, []);

            var match = profile.Match("IMGUI", NameSubject.Directory);

            Assert.Equal(NameMatchKind.Token, match.Kind);
            Assert.Equal(["Imgui"], match.MatchedTokens);
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }
    }
}
