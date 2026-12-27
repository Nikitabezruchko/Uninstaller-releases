namespace Uninstaller.Core.Paths;

/// <summary>Why a path was refused by <see cref="PathNormalizer"/> (F-007 FR-1). A code, never a text.</summary>
public enum PathRejectReason
{
    /// <summary>Not refused.</summary>
    None = 0,

    /// <summary>Empty, whitespace, "\", "/", ".", "..", or an empty registry segment (FR-2, FR-17).</summary>
    Empty,

    /// <summary>A "%…%" fragment remains after one expansion pass, or a variable expanded to "" (FR-4).</summary>
    UnexpandedVariable,

    /// <summary>Not fully qualified (FR-5).</summary>
    Relative,

    /// <summary>&lt; &gt; " | ? * or a control character (FR-10).</summary>
    InvalidCharacters,

    /// <summary>Device/volume path forms, unsupported registry hives (FR-6, FR-15).</summary>
    UnsupportedForm,

    /// <summary>':' anywhere except after the drive letter (FR-10).</summary>
    AlternateDataStream,

    /// <summary>Longer than 32 767 characters, or a segment longer than 255 (FR-12).</summary>
    TooLong,

    /// <summary>An 8.3 segment that cannot be expanded (FR-11).</summary>
    UnresolvableShortName,

    /// <summary>A segment ending with '.' or ' ' (FR-9).</summary>
    AmbiguousSegment,

    /// <summary>Registry path without an explicit view (FR-16, AC-27): view is not a defined RegistryView.</summary>
    ViewNotSpecified,
}
