using System.Reflection;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;
using static Uninstaller.Core.Tests.Findings.FindingFixtures;

namespace Uninstaller.Core.Tests.Findings;

/// <summary>F-009 FR-4–FR-6: evidence codes, category caps (S-01, S-07), raw data.</summary>
public sealed class EvidenceTests
{
    public static TheoryData<EvidenceKind, Confidence> AllKindsAndLevels()
    {
        var data = new TheoryData<EvidenceKind, Confidence>();
        foreach (var kind in Enum.GetValues<EvidenceKind>())
        {
            foreach (var confidence in Enum.GetValues<Confidence>())
            {
                data.Add(kind, confidence);
            }
        }

        return data;
    }

    /// <summary>AC-7, AC-8, AC-9: created iff the level is within the category cap.</summary>
    [Theory]
    [MemberData(nameof(AllKindsAndLevels))]
    public void Create_AllowedIffWithinCategoryCap(EvidenceKind kind, Confidence confidence)
    {
        var expectedMax = EvidenceKinds.CategoryOf(kind) switch
        {
            EvidenceCategory.ProgramAnchor => Confidence.High,
            EvidenceCategory.ExactNameStandardLocation => Confidence.Medium,
            _ => Confidence.Low,
        };

        var create = () => new Evidence(kind, confidence, A, "src");

        if (confidence <= expectedMax)
        {
            Assert.Equal(confidence, create().Confidence);
        }
        else
        {
            Assert.Throws<ArgumentException>(create);
        }
    }

    /// <summary>AC-7 (S-07), AC-8, AC-9 on the named codes.</summary>
    [Fact]
    public void Caps_OfBaseCodes()
    {
        Assert.Equal(Confidence.Low, EvidenceKinds.MaxConfidence(EvidenceKind.NameToken));
        Assert.Equal(Confidence.Low, EvidenceKinds.MaxConfidence(EvidenceKind.CommonPublisherName));
        Assert.Equal(Confidence.Medium, EvidenceKinds.MaxConfidence(EvidenceKind.ExactProgramName));
        Assert.Equal(Confidence.High, EvidenceKinds.MaxConfidence(EvidenceKind.PathInsideInstallRoot));
    }

    /// <summary>FR-5: every code carries a category (a new code without one fails here).</summary>
    [Fact]
    public void EveryEvidenceKind_HasCategoryAttribute()
    {
        foreach (var field in typeof(EvidenceKind).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            Assert.True(field.GetCustomAttribute<EvidenceCategoryAttribute>() is not null, $"{field.Name} has no [EvidenceCategory].");
        }
    }

    [Fact]
    public void UndefinedValues_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => EvidenceKinds.CategoryOf((EvidenceKind)999));
        Assert.ThrowsAny<ArgumentException>(() => new Evidence((EvidenceKind)0, Confidence.Low, A, ""));
        Assert.ThrowsAny<ArgumentException>(() => new Evidence(EvidenceKind.NameToken, (Confidence)0, A, ""));
        Assert.ThrowsAny<ArgumentException>(() => new Evidence(EvidenceKind.NameToken, Confidence.Low, null!, ""));
        Assert.ThrowsAny<ArgumentException>(() => new Evidence(EvidenceKind.NameToken, Confidence.Low, A, null!));
    }

    /// <summary>FR-6: no null keys/values, no duplicates; values may be empty.</summary>
    [Fact]
    public void Data_RejectsNullsAndDuplicates_AllowsEmptyValues()
    {
        Assert.Throws<ArgumentException>(() => new Evidence(EvidenceKind.NameToken, Confidence.Low, A, "", [new(null!, "x")]));
        Assert.Throws<ArgumentException>(() => new Evidence(EvidenceKind.NameToken, Confidence.Low, A, "", [new("k", null!)]));
        Assert.Throws<ArgumentException>(() => new Evidence(EvidenceKind.NameToken, Confidence.Low, A, "", [new("k", "1"), new("k", "2")]));

        var evidence = new Evidence(EvidenceKind.NameToken, Confidence.Low, A, "", [new(EvidenceDataKeys.Tokens, "")]);
        Assert.Equal("", evidence.Data[EvidenceDataKeys.Tokens]);
    }

    /// <summary>AC-11 + edge case: data are raw values (a path > 260 is kept whole), copied from the input.</summary>
    [Fact]
    public void Data_HoldsRawValues_Copied()
    {
        var longRoot = @"C:\Apps\" + new string('d', 300);
        var input = new Dictionary<string, string> { [EvidenceDataKeys.Root] = longRoot };

        var evidence = new Evidence(EvidenceKind.PathInsideInstallRoot, Confidence.High, A, longRoot, input);
        input[EvidenceDataKeys.Root] = "changed";

        Assert.Equal(longRoot, evidence.Data[EvidenceDataKeys.Root]);
        Assert.Equal(EvidenceKind.PathInsideInstallRoot, evidence.Kind);
        Assert.Equal(@"C:\Apps\Discord", Anchor(A).Data[EvidenceDataKeys.Root]);
    }

    /// <summary>AC-11: Core has no string resources — the reason text lives in App (F-059).</summary>
    [Fact]
    public void CoreAssembly_HasNoManifestResources()
    {
        Assert.Empty(typeof(Evidence).Assembly.GetManifestResourceNames());
    }

    [Fact]
    public void Equality_OverAllFields_SourceIgnoresCase()
    {
        var a = new Evidence(EvidenceKind.ExactProgramName, Confidence.Medium, A, @"C:\X\Discord", [new("name", "Discord")]);
        var same = new Evidence(EvidenceKind.ExactProgramName, Confidence.Medium, new ProgramId("A"), @"c:\x\discord", [new("name", "Discord")]);

        Assert.Equal(a, same);
        Assert.Equal(a.GetHashCode(), same.GetHashCode());
        Assert.NotEqual(a, new Evidence(EvidenceKind.ExactProgramName, Confidence.Medium, G, @"C:\X\Discord", [new("name", "Discord")]));
        Assert.NotEqual(a, new Evidence(EvidenceKind.ExactProgramName, Confidence.Medium, A, @"C:\X\Discord", [new("name", "DISCORD")]));
        Assert.NotEqual(a, new Evidence(EvidenceKind.ExactProgramName, Confidence.Medium, A, @"C:\X\Discord", [new("name", "Discord")], coversContents: true));
    }

    /// <summary>S-05: program ids are ordinal — "a" and "A" are different programs.</summary>
    [Fact]
    public void ProgramId_IsOrdinal_AndNonEmpty()
    {
        Assert.NotEqual(new ProgramId("a"), new ProgramId("A"));
        Assert.Throws<ArgumentException>(() => new ProgramId(" "));
        Assert.ThrowsAny<ArgumentException>(() => new ProgramId(null!));
    }
}
