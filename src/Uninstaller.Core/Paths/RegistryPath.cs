using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Paths;

/// <summary>
/// Normalized registry key path (S-19, S-04). Canonical identity = (<see cref="Hive"/>, <see cref="PhysicalSubKey"/>): the
/// physical key as a 64-bit process sees it (<see cref="RegistryViewMapping.ToPhysical"/> — the single definition, ADR-009 p.8).
/// Equality, ancestry and <see cref="Parent"/> work on the physical form, so HKLM\SOFTWARE\X (32) == HKLM\SOFTWARE\WOW6432Node\X (64)
/// (F-007 FR-19). Names are kept exactly (trailing spaces/dots of enumerated names are significant). <see cref="OriginalView"/> and
/// <see cref="OriginalSubKey"/> are for display only. Access: IRegistry(Hive, Registry64, PhysicalSubKey). Immutable, thread-safe.
/// Created only by <see cref="PathNormalizer"/>.
/// </summary>
public sealed class RegistryPath : IEquatable<RegistryPath>
{
    private readonly string[] _segments;

    internal RegistryPath(RegistryHive hive, string physicalSubKey, RegistryView originalView, string originalSubKey)
    {
        Hive = hive;
        PhysicalSubKey = physicalSubKey;
        _segments = physicalSubKey.Length == 0 ? [] : physicalSubKey.Split('\\');
        OriginalView = originalView;
        OriginalSubKey = originalSubKey;
    }

    public RegistryHive Hive { get; }

    /// <summary>"" = hive root.</summary>
    public string PhysicalSubKey { get; }

    /// <summary>Physical segments.</summary>
    public IReadOnlyList<string> Segments => _segments;

    public RegistryView OriginalView { get; }

    public string OriginalSubKey { get; }

    public bool IsHiveRoot => _segments.Length == 0;

    /// <summary>Last physical segment; "HKLM"/"HKCU" for a hive root.</summary>
    public string Name => _segments.Length == 0 ? HiveName(Hive) : _segments[^1];

    /// <summary>Physical parent (OriginalView = Registry64); null for a hive root.</summary>
    public RegistryPath? Parent
    {
        get
        {
            if (IsHiveRoot)
            {
                return null;
            }

            var parent = string.Join('\\', _segments[..^1]);
            return new RegistryPath(Hive, parent, RegistryView.Registry64, parent);
        }
    }

    /// <summary>Same hive and a strict segment prefix of the physical form, ordinal ignore case.</summary>
    public bool IsAncestorOf(RegistryPath other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (Hive != other.Hive || _segments.Length >= other._segments.Length)
        {
            return false;
        }

        for (var i = 0; i < _segments.Length; i++)
        {
            if (!string.Equals(_segments[i], other._segments[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    public bool IsDescendantOf(RegistryPath other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return other.IsAncestorOf(this);
    }

    public bool Equals(RegistryPath? other) =>
        other is not null
        && (ReferenceEquals(this, other)
            || (Hive == other.Hive && string.Equals(PhysicalSubKey, other.PhysicalSubKey, StringComparison.OrdinalIgnoreCase)));

    public override bool Equals(object? obj) => Equals(obj as RegistryPath);

    public override int GetHashCode() => HashCode.Combine(Hive, StringComparer.OrdinalIgnoreCase.GetHashCode(PhysicalSubKey));

    /// <summary>"HKLM\SOFTWARE\Valve [32]" — display only (original form).</summary>
    public override string ToString()
    {
        var view = OriginalView == RegistryView.Registry32 ? "32" : "64";
        return OriginalSubKey.Length == 0 ? $"{HiveName(Hive)} [{view}]" : $@"{HiveName(Hive)}\{OriginalSubKey} [{view}]";
    }

    public static bool operator ==(RegistryPath? left, RegistryPath? right) => left is null ? right is null : left.Equals(right);

    public static bool operator !=(RegistryPath? left, RegistryPath? right) => !(left == right);

    internal static string HiveName(RegistryHive hive) => hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU";
}
