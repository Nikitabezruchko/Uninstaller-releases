using Uninstaller.Core.Findings;

namespace Uninstaller.Core.Anchors;

/// <summary>
/// Name identity of one program (F-010): clean names, tokens, exact names, the "common publisher" flag, and matching of one name.
/// Immutable, thread-safe; pure functions of the inputs (FR-12). Comparison is ordinal ignore case (FR-7).
/// </summary>
public sealed class NameProfile
{
    private const int MinLength = 4;

    private readonly string? _compactExactName;
    private readonly string? _compactExactPublisher;
    private readonly string? _nameWithoutPublisher;
    private readonly string? _compactNameWithoutPublisher;
    private readonly bool _singleWordVariant;
    private readonly string? _plusName; // "Logi Options+" → "Logi Options Plus"
    private readonly string? _compactPlusName;
    private readonly string? _plusNameWithoutPublisher;
    private readonly string? _compactPlusNameWithoutPublisher;
    private readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> _tokens;

    private NameProfile(
        string cleanName,
        string? exactName,
        string? nameWithoutPublisher,
        string cleanPublisher,
        PublisherCommonness commonness,
        string[] programTokens,
        string[] publisherTokens)
    {
        CleanName = cleanName;
        ExactName = exactName;
        CleanPublisher = cleanPublisher;
        ExactPublisher = cleanPublisher.Length == 0 ? null : cleanPublisher;
        PublisherCommonness = commonness;
        IsCommonPublisher = commonness != PublisherCommonness.NotCommon;
        ProgramTokens = Array.AsReadOnly(programTokens);
        PublisherTokens = Array.AsReadOnly(publisherTokens);
        _compactExactName = exactName is null ? null : Compact(exactName);
        _compactExactPublisher = ExactPublisher is null ? null : Compact(ExactPublisher);
        _nameWithoutPublisher = nameWithoutPublisher;
        _compactNameWithoutPublisher = nameWithoutPublisher is null ? null : Compact(nameWithoutPublisher);
        _singleWordVariant = nameWithoutPublisher is not null && WordCount(nameWithoutPublisher) == 1;
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        tokens.UnionWith(programTokens);
        tokens.UnionWith(publisherTokens);
        _tokens = tokens.GetAlternateLookup<ReadOnlySpan<char>>();
        _plusName = PlusForm(exactName);
        _plusNameWithoutPublisher = PlusForm(nameWithoutPublisher);
        _compactPlusNameWithoutPublisher = _plusNameWithoutPublisher is null ? null : Compact(_plusNameWithoutPublisher);
        _compactPlusName = _plusName is null ? null : Compact(_plusName);
        ExactNameForms = Forms(exactName, _compactExactName, nameWithoutPublisher, _compactNameWithoutPublisher, _plusName, _compactPlusName,
            _plusNameWithoutPublisher, _compactPlusNameWithoutPublisher);
        ExactPublisherForms = IsCommonPublisher ? [] : Forms(ExactPublisher, _compactExactPublisher);
    }

    /// <summary>Why the publisher is (not) "common" (F-010 FR-8); <see cref="IsCommonPublisher"/> ⇔ ≠ NotCommon.</summary>
    public PublisherCommonness PublisherCommonness { get; }

    /// <summary>F-082 S-06 dictionaries: every exact program-name form (exact, compact, without the leading publisher word, its compact).</summary>
    internal IReadOnlyList<string> ExactNameForms { get; }

    /// <summary>Exact forms of a NOT common publisher; empty for a common one.</summary>
    internal IReadOnlyList<string> ExactPublisherForms { get; }

    public string CleanName { get; }

    /// <summary>null when the clean name is shorter than 4 runes or consists only of stop words and numbers (FR-3).</summary>
    public string? ExactName { get; }

    public string CleanPublisher { get; }

    /// <summary>null iff <see cref="CleanPublisher"/> is "". FR-3 does not apply: such a publisher is always "common" → Low only.</summary>
    public string? ExactPublisher { get; }

    /// <summary>FR-8: built-in list, a publisher of another installed program, or empty/short/stop words only.</summary>
    public bool IsCommonPublisher { get; }

    public IReadOnlyList<string> ProgramTokens { get; }

    public IReadOnlyList<string> PublisherTokens { get; }

    /// <param name="otherPublishers">Raw publishers of OTHER installed programs (outside the targets), from F-027.</param>
    /// <param name="stopWords">null → <see cref="StopWords.Default"/>.</param>
    public static NameProfile Create(string? displayName, string? publisher, IEnumerable<string?> otherPublishers, StopWords? stopWords = null,
        IReadOnlyCollection<string>? ignoredTokens = null)
    {
        ArgumentNullException.ThrowIfNull(otherPublishers);
        stopWords ??= StopWords.Default;

        var cleanName = NameCleaner.CleanProgramName(displayName);
        var cleanPublisher = NameCleaner.CleanPublisherName(publisher);
        var programTokens = Tokenize(cleanName, stopWords);
        if (ignoredTokens is { Count: > 0 })
        {
            programTokens = [.. programTokens.Where(t => !ignoredTokens.Contains(t, StringComparer.OrdinalIgnoreCase))];
        }

        var publisherTokens = Tokenize(cleanPublisher, stopWords);
        // FR-3 as written: "OBS Studio" keeps its exact name (AC-9) although it has no token ("OBS" < 4, "Studio" is a stop word).
        var exactName = IsDistinctive(cleanName, stopWords) ? cleanName : null;
        var commonness = Commonness(cleanPublisher, otherPublishers, stopWords);
        // F-029 FR-3 variant, NOT for a built-in / not distinctive publisher: "Edge" must not become an exact name of "Microsoft Edge"
        // (S-07, P-04 safety T-1, QaM1NameTokenTests) — the variant would make a generic word Medium.
        var withoutPublisher = commonness is PublisherCommonness.NotCommon or PublisherCommonness.SharedWithInstalledProgram
            ? WithoutLeadingPublisherWord(cleanName, cleanPublisher, stopWords)
            : null;
        return new NameProfile(cleanName, exactName, withoutPublisher, cleanPublisher, commonness, programTokens, publisherTokens);
    }

    /// <summary>F-029 FR-3: "Adobe Acrobat" by "Adobe" → "Acrobat" when the first word of the name is a word of the publisher and the
    /// rest is still distinctive; otherwise null.</summary>
    private static string? WithoutLeadingPublisherWord(string cleanName, string cleanPublisher, StopWords stopWords)
    {
        if (cleanPublisher.Length == 0)
        {
            return null;
        }

        var words = new NameWords(cleanName);
        if (!words.MoveNext())
        {
            return null;
        }

        var first = words.Current;
        var firstSpan = cleanName.AsSpan(first.Start, first.Length);
        var inPublisher = false;
        foreach (var word in new NameWords(cleanPublisher))
        {
            if (cleanPublisher.AsSpan(word.Start, word.Length).Equals(firstSpan, StringComparison.OrdinalIgnoreCase))
            {
                inPublisher = true;
                break;
            }
        }

        if (!inPublisher || !words.MoveNext())
        {
            return null;
        }

        var rest = NameWords.CollapseWhitespace(cleanName.AsSpan(words.Current.Start)).ToString().Trim();
        return IsDistinctive(rest, stopWords) && !rest.Equals(cleanName, StringComparison.OrdinalIgnoreCase) ? rest : null;
    }

    private static string[] Forms(params string?[] forms)
    {
        var result = new List<string>();
        foreach (var form in forms)
        {
            if (form is not null && !result.Contains(form, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(form);
            }
        }

        return [.. result];
    }

    /// <summary>Folders and keys often spell the sign: "Logi Options+" keeps its files in "LogiOptionsPlus".</summary>
    internal static string SpellPlus(string name) =>
        NameWords.CollapseWhitespace(name.Replace("+", " Plus ", StringComparison.Ordinal)).ToString();

    private static string? PlusForm(string? name) => name is not null && name.Contains('+', StringComparison.Ordinal) ? SpellPlus(name) : null;

    private static int WordCount(string name)
    {
        var count = 0;
        foreach (var _ in new NameWords(name))
        {
            count++;
        }

        return count;
    }

    /// <summary>FR-10: the strongest match of one name (last path segment, file name, key name). null/"" → None.</summary>
    public NameMatch Match(string? name, NameSubject subject)
    {
        if (string.IsNullOrEmpty(name))
        {
            return NameMatch.None;
        }

        var exactPart = name.AsSpan();
        if (subject == NameSubject.File && exactPart.LastIndexOf('.') is > 0 and var dot)
        {
            exactPart = exactPart[..dot];
        }

        exactPart = NameWords.CollapseWhitespace(exactPart);
        if (IsExact(exactPart, ExactName, _compactExactName) || IsExact(exactPart, _plusName, _compactPlusName))
        {
            return new NameMatch(NameMatchKind.ExactProgramName, []);
        }

        if (IsExact(exactPart, _nameWithoutPublisher, _compactNameWithoutPublisher)
            || IsExact(exactPart, _plusNameWithoutPublisher, _compactPlusNameWithoutPublisher))
        {
            return new NameMatch(NameMatchKind.ExactProgramName, []) { SingleWordVariantOnly = _singleWordVariant };
        }

        if (IsExact(exactPart, ExactPublisher, _compactExactPublisher))
        {
            return new NameMatch(NameMatchKind.ExactPublisherName, []);
        }

        // Tokens: words of the FULL name (with the extension) — whole-word matches only (S-07).
        List<string>? matched = null;
        foreach (var word in new NameWords(name))
        {
            if (word.RuneCount >= MinLength
                && _tokens.TryGetValue(name.AsSpan(word.Start, word.Length), out var token)
                && (matched is null || !matched.Contains(token)))
            {
                (matched ??= []).Add(token);
            }
        }

        return matched is null ? NameMatch.None : new NameMatch(NameMatchKind.Token, matched.AsReadOnly());
    }

    /// <summary>Match + evidence code + level; null for None. An exact common publisher → <see cref="EvidenceKind.CommonPublisherName"/>.</summary>
    public NameAssessment? Assess(string? name, NameSubject subject, bool isStandardLocation)
    {
        var match = Match(name, subject);
        var code = match.Kind switch
        {
            NameMatchKind.ExactProgramName => EvidenceKind.ExactProgramName,
            NameMatchKind.ExactPublisherName => IsCommonPublisher ? EvidenceKind.CommonPublisherName : EvidenceKind.ExactPublisherName,
            NameMatchKind.Token => EvidenceKind.NameToken,
            _ => (EvidenceKind?)null,
        };
        if (code is not { } kind || NameConfidence.Hint(match.Kind, IsCommonPublisher, isStandardLocation) is not { } hint)
        {
            return null;
        }

        // Double protection (S-01/S-07): never above the cap of the code — Evidence would throw otherwise.
        var max = EvidenceKinds.MaxConfidence(kind);
        return new NameAssessment(match, kind, hint > max ? max : hint);
    }

    private static bool IsExact(ReadOnlySpan<char> name, string? exact, string? compact) =>
        exact is not null
        && (name.Equals(exact, StringComparison.OrdinalIgnoreCase)
            || (compact is not null && name.Equals(compact, StringComparison.OrdinalIgnoreCase)));

    /// <summary>FR-4, FR-5: words of ≥ 4 runes, not digits only, not stop words; unique (ordinal ignore case), in order.</summary>
    private static string[] Tokenize(string clean, StopWords stopWords)
    {
        var tokens = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenLookup = seen.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var word in new NameWords(clean))
        {
            var span = clean.AsSpan(word.Start, word.Length);
            if (word.RuneCount >= MinLength && !word.IsDigitsOnly && !stopWords.Contains(span) && seenLookup.Add(span))
            {
                tokens.Add(span.ToString());
            }
        }

        return [.. tokens];
    }

    /// <summary>FR-8.</summary>
    private static PublisherCommonness Commonness(string cleanPublisher, IEnumerable<string?> otherPublishers, StopWords stopWords)
    {
        // 3. Empty, shorter than 4, or nothing but stop words and numbers.
        if (!IsDistinctive(cleanPublisher, stopWords))
        {
            return PublisherCommonness.NotDistinctive;
        }

        // 1. Built-in list.
        if (CommonPublishers.Contains(cleanPublisher))
        {
            return PublisherCommonness.BuiltIn;
        }

        // 2. The same clean publisher as another installed program.
        foreach (var other in otherPublishers)
        {
            if (string.Equals(NameCleaner.CleanPublisherName(other), cleanPublisher, StringComparison.OrdinalIgnoreCase))
            {
                return PublisherCommonness.SharedWithInstalledProgram;
            }
        }

        return PublisherCommonness.NotCommon;
    }

    /// <summary>FR-3 / FR-8.3: at least 4 runes and at least one word that is neither a stop word nor a number.</summary>
    private static bool IsDistinctive(string clean, StopWords stopWords)
    {
        if (NameWords.RuneCount(clean) < MinLength)
        {
            return false;
        }

        foreach (var word in new NameWords(clean))
        {
            if (!word.IsDigitsOnly && !stopWords.Contains(clean.AsSpan(word.Start, word.Length)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Only whitespace, '-', '_', '.' are removed: "OBS Studio" → "OBSStudio", "Notepad++" stays (design §8 p.5). null when the
    /// compact form is shorter than 4 runes (FR-3, S-07): "S.A.M." must not make the folder "SAM" an exact name.
    /// </summary>
    private static string? Compact(string name)
    {
        var compact = NameWords.Compact(name);
        return NameWords.RuneCount(compact) >= MinLength ? compact : null;
    }
}

/// <summary>F-010 FR-8: why a publisher is "common" (S-07). Order of the checks: not distinctive → built-in → shared.</summary>
public enum PublisherCommonness
{
    NotCommon,

    /// <summary>Empty, shorter than 4 runes, or only stop words and numbers.</summary>
    NotDistinctive,

    /// <summary>The built-in list (Microsoft, Google, Adobe, …).</summary>
    BuiltIn,

    /// <summary>The publisher of another installed program (outside the targets).</summary>
    SharedWithInstalledProgram,
}
