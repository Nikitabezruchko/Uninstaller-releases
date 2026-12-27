using Uninstaller.Core.Findings;

namespace Uninstaller.Core.Anchors;

/// <summary>What the compared name is. <see cref="File"/>: the last extension is dropped for the exact match (F-010 FR-10).</summary>
public enum NameSubject
{
    File,
    Directory,
    RegistryKey,
}

/// <summary>Kind of a name match, ascending strength.</summary>
public enum NameMatchKind
{
    None,
    Token,
    ExactPublisherName,
    ExactProgramName,
}

/// <summary>Result of matching one name. <see cref="MatchedTokens"/> — profile tokens found as whole words, only for Token.</summary>
/// <remarks>Equality compares <see cref="MatchedTokens"/> by reference — compare <see cref="Kind"/> and the token sequence instead.</remarks>
public readonly record struct NameMatch(NameMatchKind Kind, IReadOnlyList<string> MatchedTokens)
{
    /// <summary>Never null (also for <c>default(NameMatch)</c>).</summary>
    public IReadOnlyList<string> MatchedTokens { get => field ?? []; init => field = value; } = MatchedTokens;

    public static NameMatch None { get; } = new(NameMatchKind.None, []);

    /// <summary>The name matched only the variant "name without the publisher word" and that variant is one word ("Studio" of
    /// "Zorbix Studio"): a generic word, so a candidate of a target found by it directly in a standard location is Low (S-07).
    /// Assess does not lower the level itself: a foreign program must still conflict by it (S-06).</summary>
    public bool SingleWordVariantOnly { get; init; }
}

/// <summary>A match with its evidence code and confidence (always ≤ <see cref="EvidenceKinds.MaxConfidence"/>, never High).</summary>
public readonly record struct NameAssessment(NameMatch Match, EvidenceKind EvidenceKind, Confidence Confidence);
