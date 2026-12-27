using System.Collections.ObjectModel;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Findings;

/// <summary>
/// Why a target is considered a trace of a program (F-009 FR-4–FR-6, S-01). Immutable, thread-safe. No localized text: Kind is a
/// code, Data — raw values (paths, names). The confidence cannot exceed the cap of the code's category.
/// </summary>
public sealed class Evidence : IEquatable<Evidence>
{
    private static readonly ReadOnlyDictionary<string, string> EmptyData = new(new Dictionary<string, string>(StringComparer.Ordinal));

    /// <exception cref="ArgumentException">Confidence above <see cref="EvidenceKinds.MaxConfidence"/>; undefined kind/confidence;
    /// null program or source; a null/duplicate key or a null value in <paramref name="data"/>.</exception>
    public Evidence(
        EvidenceKind kind,
        Confidence confidence,
        ProgramId program,
        string source,
        IEnumerable<KeyValuePair<string, string>>? data = null,
        bool coversContents = false)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(source);
        if (!Enum.IsDefined(confidence))
        {
            throw new ArgumentOutOfRangeException(nameof(confidence), confidence, "Undefined confidence.");
        }

        var max = EvidenceKinds.MaxConfidence(kind);
        if (confidence > max)
        {
            throw new ArgumentException($"{kind} allows at most {max} confidence (S-01), got {confidence}.", nameof(confidence));
        }

        Kind = kind;
        Confidence = confidence;
        Program = program;
        Source = source;
        Data = CopyData(data, nameof(data));
        CoversContents = coversContents;
    }

    public EvidenceKind Kind { get; }

    public Confidence Confidence { get; }

    /// <summary>Program whose anchors produced the evidence: a removal target (candidates) or a foreign program (SkipReason).</summary>
    public ProgramId Program { get; }

    /// <summary>What produced the evidence: path, key\value, anchor. May be "" but never null.</summary>
    public string Source { get; }

    /// <summary>Raw values for the localized text. Ordinal keys; a copy of the input.</summary>
    public IReadOnlyDictionary<string, string> Data { get; }

    /// <summary>F-082 FR-6: the evidence covers the contents of a folder.</summary>
    public bool CoversContents { get; }

    /// <summary>Value equality over all fields (Source — ordinal ignore case, Data — ordinal). Collapses exact duplicates.</summary>
    public bool Equals(Evidence? other)
    {
        if (other is null)
        {
            return false;
        }

        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (Kind != other.Kind
            || Confidence != other.Confidence
            || CoversContents != other.CoversContents
            || !Program.Equals(other.Program)
            || !string.Equals(Source, other.Source, StringComparison.OrdinalIgnoreCase)
            || Data.Count != other.Data.Count)
        {
            return false;
        }

        foreach (var (key, value) in Data)
        {
            if (!other.Data.TryGetValue(key, out var otherValue) || !string.Equals(value, otherValue, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    public override bool Equals(object? obj) => Equals(obj as Evidence);

    public override int GetHashCode() =>
        HashCode.Combine(Kind, Confidence, Program, StringComparer.OrdinalIgnoreCase.GetHashCode(Source), CoversContents, Data.Count);

    public override string ToString() => $"{Kind} ({Confidence}) for {Program}: {Source}";

    internal static IReadOnlyDictionary<string, string> CopyData(IEnumerable<KeyValuePair<string, string>>? data, string paramName)
    {
        if (data is null)
        {
            return EmptyData;
        }

        Dictionary<string, string>? copy = null;
        foreach (var (key, value) in data)
        {
            if (key is null)
            {
                throw new ArgumentException("Evidence data contains a null key.", paramName);
            }

            if (value is null)
            {
                throw new ArgumentException($"Evidence data value of '{key}' is null.", paramName);
            }

            copy ??= new Dictionary<string, string>(StringComparer.Ordinal);
            if (!copy.TryAdd(key, value))
            {
                throw new ArgumentException($"Evidence data contains a duplicate key '{key}'.", paramName);
            }
        }

        return copy is null ? EmptyData : new ReadOnlyDictionary<string, string>(copy);
    }
}
