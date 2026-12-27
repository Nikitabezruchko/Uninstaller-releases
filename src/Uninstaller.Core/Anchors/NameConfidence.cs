using Uninstaller.Core.Findings;

namespace Uninstaller.Core.Anchors;

/// <summary>F-010 FR-11 — THE single table of confidence hints for name matches (S-01/S-07). Never returns High (AC-16).</summary>
public static class NameConfidence
{
    /// <returns>null for <see cref="NameMatchKind.None"/> (not evidence).</returns>
    /// <exception cref="ArgumentOutOfRangeException">An undefined kind.</exception>
    public static Confidence? Hint(NameMatchKind kind, bool isCommonPublisher, bool isStandardLocation) => kind switch
    {
        NameMatchKind.ExactProgramName => isStandardLocation ? Confidence.Medium : Confidence.Low,
        NameMatchKind.ExactPublisherName => !isCommonPublisher && isStandardLocation ? Confidence.Medium : Confidence.Low,
        NameMatchKind.Token => Confidence.Low,
        NameMatchKind.None => null,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Undefined name match kind."),
    };
}
