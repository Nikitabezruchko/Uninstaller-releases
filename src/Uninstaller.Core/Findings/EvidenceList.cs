using System.Collections.Immutable;

namespace Uninstaller.Core.Findings;

/// <summary>Validated evidence lists: non-empty, no null element, exact duplicates collapsed (first occurrence order kept).</summary>
internal static class EvidenceList
{
    private const int LinearSearchLimit = 16;

    /// <exception cref="ArgumentNullException"><paramref name="evidence"/> is null.</exception>
    /// <exception cref="ArgumentException">A null element, or the result is empty.</exception>
    public static ImmutableArray<Evidence> Build(IEnumerable<Evidence> evidence, string paramName) =>
        Append(ImmutableArray<Evidence>.Empty, evidence, paramName);

    /// <summary>F-028 merge: <paramref name="existing"/> + new items, exact duplicates (<see cref="Evidence.Equals(Evidence?)"/>) collapsed.</summary>
    public static ImmutableArray<Evidence> Append(ImmutableArray<Evidence> existing, IEnumerable<Evidence> evidence, string paramName)
    {
        ArgumentNullException.ThrowIfNull(evidence, paramName);
        var builder = existing.ToBuilder();

        // Linear search is fastest for the usual 1–3 items; a set takes over for big merges (P-04 review R1-4).
        HashSet<Evidence>? seen = null;
        foreach (var item in evidence)
        {
            if (item is null)
            {
                throw new ArgumentException("The evidence list contains a null element (S-01).", paramName);
            }

            if (seen is null && builder.Count > LinearSearchLimit)
            {
                seen = [.. builder];
            }

            if (seen is null ? !builder.Contains(item) : seen.Add(item))
            {
                builder.Add(item);
            }
        }

        return builder.Count == 0
            ? throw new ArgumentException("At least one evidence is required (S-01).", paramName)
            : builder.DrainToImmutable();
    }

    /// <summary>S-01: the confidence is the maximum over the evidence — computed only here.</summary>
    public static Confidence MaxConfidence(ImmutableArray<Evidence> evidence)
    {
        var max = evidence[0].Confidence;
        for (var i = 1; i < evidence.Length; i++)
        {
            if (evidence[i].Confidence > max)
            {
                max = evidence[i].Confidence;
            }
        }

        return max;
    }
}
