namespace Uninstaller.Core.Programs.Icons;

public enum IconSourceKind
{
    File,
    PackageLogo,
}

/// <summary>Cache identity of an icon source. <see cref="Path"/> is <c>NormalizedPath.Value</c>; paths compare ordinal ignore case (Windows).</summary>
public readonly record struct IconKey(IconSourceKind Kind, string Path, int Index) : IEquatable<IconKey>
{
    public bool Equals(IconKey other) =>
        Kind == other.Kind && Index == other.Index && string.Equals(Path, other.Path, StringComparison.OrdinalIgnoreCase);

    public override int GetHashCode() => HashCode.Combine(Kind, Index, StringComparer.OrdinalIgnoreCase.GetHashCode(Path ?? string.Empty));
}

/// <summary>A source ready for extraction. <paramref name="Version"/>: "" or the Store package version (the Store key is PFN + version, F-021 FR-7).</summary>
public readonly record struct IconSource(IconKey Key, string Version);
