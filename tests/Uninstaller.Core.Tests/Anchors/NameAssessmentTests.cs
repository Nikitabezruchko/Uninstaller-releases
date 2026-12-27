using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Tests.Anchors;

/// <summary>F-010 FR-8, FR-9, FR-11 (S-01, S-07): evidence code and confidence hint.</summary>
public sealed class NameAssessmentTests
{
    /// <summary>AC-12: Microsoft is common; the folder "Microsoft" is the exact publisher name, Low even in a standard location.</summary>
    [Fact]
    public void CommonPublisher_Microsoft_IsLowEvenInStandardLocation()
    {
        var profile = NameProfile.Create("Microsoft Teams", "Microsoft Corporation", []);

        var assessment = profile.Assess("Microsoft", NameSubject.Directory, isStandardLocation: true);

        Assert.True(profile.IsCommonPublisher);
        Assert.Equal(NameMatchKind.ExactPublisherName, assessment!.Value.Match.Kind);
        Assert.Equal(EvidenceKind.CommonPublisherName, assessment.Value.EvidenceKind);
        Assert.Equal(Confidence.Low, assessment.Value.Confidence);
    }

    /// <summary>AC-13 (FR-8.2) and AC-14.</summary>
    [Theory]
    [InlineData(true, true, Confidence.Low)]
    [InlineData(false, true, Confidence.Medium)]
    [InlineData(false, false, Confidence.Low)]
    public void Contoso_CommonOnlyWhenAnotherProgramShares(bool otherProgram, bool standard, Confidence expected)
    {
        string?[] others = otherProgram ? ["Contoso, Ltd.", null] : ["Igor Pavlov"];
        var profile = NameProfile.Create("Contoso Sync", "Contoso Ltd", others);

        var assessment = profile.Assess("Contoso", NameSubject.Directory, standard)!.Value;

        Assert.Equal(otherProgram, profile.IsCommonPublisher);
        Assert.Equal(otherProgram ? EvidenceKind.CommonPublisherName : EvidenceKind.ExactPublisherName, assessment.EvidenceKind);
        Assert.Equal(expected, assessment.Confidence);
    }

    /// <summary>AC-15 (FR-8.1, FR-8.3).</summary>
    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("HP")]
    [InlineData("HP Inc.")]
    [InlineData("Data Systems")]
    [InlineData("Valve Corporation")]
    [InlineData("Software 2024")]
    [InlineData("Foo")]
    public void CommonPublishers(string? publisher)
    {
        Assert.True(NameProfile.Create("Discord", publisher, []).IsCommonPublisher);
    }

    [Fact]
    public void OrdinaryPublisher_IsNotCommon()
    {
        Assert.False(NameProfile.Create("Discord", "Discord Inc.", ["Igor Pavlov"]).IsCommonPublisher);
    }

    /// <summary>S-07: a token of a common publisher ("Epic") is a NameToken, Low — even in a standard location.</summary>
    [Fact]
    public void CommonPublisherToken_IsLow()
    {
        var profile = NameProfile.Create("Epic Games Launcher", "Epic Games, Inc.", []);

        var assessment = profile.Assess("Epic Online Services", NameSubject.Directory, isStandardLocation: true)!.Value;

        Assert.True(profile.IsCommonPublisher);
        Assert.Equal(EvidenceKind.NameToken, assessment.EvidenceKind);
        Assert.Equal(Confidence.Low, assessment.Confidence);
        Assert.Equal(["Epic"], assessment.Match.MatchedTokens);
    }

    /// <summary>R1-3: default(NameMatch) never exposes a null token list.</summary>
    [Fact]
    public void DefaultNameMatch_HasEmptyTokens()
    {
        Assert.Empty(default(NameMatch).MatchedTokens);
    }

    /// <summary>AC-17.</summary>
    [Theory]
    [InlineData("Discord", true, EvidenceKind.ExactProgramName, Confidence.Medium)]
    [InlineData("Discord", false, EvidenceKind.ExactProgramName, Confidence.Low)]
    [InlineData("discord-backup", true, EvidenceKind.NameToken, Confidence.Low)]
    public void Discord_Levels(string folder, bool standard, EvidenceKind kind, Confidence expected)
    {
        var assessment = NameProfile.Create("Discord", "Discord Inc.", []).Assess(folder, NameSubject.Directory, standard)!.Value;

        Assert.Equal(kind, assessment.EvidenceKind);
        Assert.Equal(expected, assessment.Confidence);
    }

    /// <summary>AC-16: never High, for every kind × common × location.</summary>
    [Fact]
    public void Hint_IsNeverHigh()
    {
        foreach (var kind in Enum.GetValues<NameMatchKind>())
        {
            foreach (var common in new[] { false, true })
            {
                foreach (var standard in new[] { false, true })
                {
                    var hint = NameConfidence.Hint(kind, common, standard);
                    Assert.NotEqual(Confidence.High, hint);
                    Assert.Equal(kind == NameMatchKind.None, hint is null);
                }
            }
        }
    }

    /// <summary>AC-16 / S-01: whatever Assess returns makes a valid Evidence (code and level compatible).</summary>
    [Theory]
    [InlineData("Discord", "Discord Inc.", "Discord")]
    [InlineData("Discord", "Discord Inc.", "discord.log")]
    [InlineData("Microsoft Teams", "Microsoft Corporation", "Microsoft")]
    [InlineData("Discord", "Discord Inc.", "DiscordInc")]
    public void Assess_AlwaysProducesValidEvidence(string program, string publisher, string name)
    {
        var profile = NameProfile.Create(program, publisher, []);
        foreach (var subject in Enum.GetValues<NameSubject>())
        {
            foreach (var standard in new[] { false, true })
            {
                if (profile.Assess(name, subject, standard) is { } assessment)
                {
                    var evidence = new Evidence(assessment.EvidenceKind, assessment.Confidence, new ProgramId("A"), name);
                    Assert.NotEqual(Confidence.High, evidence.Confidence);
                }
            }
        }
    }
}
