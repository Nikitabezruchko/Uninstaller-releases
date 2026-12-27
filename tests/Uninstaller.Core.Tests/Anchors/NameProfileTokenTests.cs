using Uninstaller.Core.Anchors;

namespace Uninstaller.Core.Tests.Anchors;

/// <summary>F-010 FR-3 – FR-6: tokens and exact names.</summary>
public sealed class NameProfileTokenTests
{
    /// <summary>AC-3.</summary>
    [Fact]
    public void VisualStudioCode_TokensVisualAndCode()
    {
        var profile = NameProfile.Create("Visual Studio Code", "Microsoft Corporation", []);

        Assert.Equal(["Visual", "Code"], profile.ProgramTokens);
        Assert.Equal("Visual Studio Code", profile.ExactName);
    }

    /// <summary>AC-4.</summary>
    [Fact]
    public void Obs_NoNameTokens_NoExactName_PublisherTokenProject()
    {
        var profile = NameProfile.Create("OBS 30.0", "OBS Project", []);

        Assert.Equal("OBS", profile.CleanName);
        Assert.Empty(profile.ProgramTokens);
        Assert.Null(profile.ExactName);
        Assert.Equal(["Project"], profile.PublisherTokens);
    }

    /// <summary>AC-6: a name of stop words only gives nothing.</summary>
    [Fact]
    public void StopWordsOnly_NoTokens_NoExactName_NoMatch()
    {
        var profile = NameProfile.Create("Game Launcher", null, []);

        Assert.Empty(profile.ProgramTokens);
        Assert.Null(profile.ExactName);
        Assert.Equal(NameMatchKind.None, profile.Match("Game Launcher", NameSubject.Directory).Kind);
    }

    /// <summary>AC-18.</summary>
    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    public void EmptyInputs_NoTokens_NoMatch(string? name, string? publisher)
    {
        var profile = NameProfile.Create(name, publisher, [null]);

        Assert.Empty(profile.ProgramTokens);
        Assert.Empty(profile.PublisherTokens);
        Assert.Null(profile.ExactName);
        Assert.Null(profile.ExactPublisher);
        Assert.Equal(NameMatch.None.Kind, profile.Match("Discord", NameSubject.Directory).Kind);
        Assert.Null(profile.Assess("Discord", NameSubject.Directory, isStandardLocation: true));
    }

    /// <summary>Edge cases: symbols only, CJK, digits-only words, repeated words.</summary>
    [Theory]
    [InlineData("!!!", new string[0], false)]
    [InlineData("++", new string[0], false)]
    [InlineData("腾讯QQ", new[] { "腾讯QQ" }, true)]
    [InlineData("腾讯", new string[0], false)]
    [InlineData("Battle 1080 Battle", new[] { "Battle" }, true)]
    [InlineData("Notepad++", new[] { "Notepad" }, true)]
    [InlineData("PC Manager", new string[0], true)]                       // FR-3 as accepted: a short non-stop word keeps the exact name
    [InlineData("Go Tools", new string[0], true)]
    public void Tokens_EdgeCases(string name, string[] tokens, bool hasExactName)
    {
        var profile = NameProfile.Create(name, null, []);

        Assert.Equal(tokens, profile.ProgramTokens);
        Assert.Equal(hasExactName, profile.ExactName is not null);
    }

    /// <summary>AC-19: an added stop word removes the token, no logic change.</summary>
    [Fact]
    public void AddedStopWord_RemovesToken()
    {
        var profile = NameProfile.Create("Visual Studio Code", null, [], new StopWords(["studio", "visual"]));

        Assert.Equal(["Code"], profile.ProgramTokens);
        Assert.False(StopWords.Default.Contains("visual"));
        Assert.True(StopWords.Default.Contains("LAUNCHER"));
    }
}
