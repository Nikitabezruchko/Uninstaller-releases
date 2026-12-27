using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Findings;

/// <summary>
/// Kind of a removal target (ARCHITECTURE §2.4, F-009 FR-1). Immutable. Paths are normalized (S-19): raw strings go to SafetyGuard
/// as TargetRequest. String identifiers are validated both in the constructor and in the init accessor, so
/// <c>target with { ServiceName = "" }</c> throws too (FR-2). Equality (FR-3): same kind and equal identifying data — see each type.
/// </summary>
public abstract record FindingTarget
{
    /// <summary>FR-2: null → ArgumentNullException; empty or whitespace → ArgumentException.</summary>
    private protected static string RequireIdentifier(string? value, string name)
    {
        ArgumentNullException.ThrowIfNull(value, name);
        return string.IsNullOrWhiteSpace(value) ? throw new ArgumentException("The identifier is empty or whitespace.", name) : value;
    }
}

/// <summary>A file, a directory or a reparse point (the link itself). Equal by path (F-007) AND IsDirectory.</summary>
public sealed record FileSystemTarget(NormalizedPath Path, bool IsDirectory) : FindingTarget
{
    public NormalizedPath Path { get; init => field = value ?? throw new ArgumentNullException(nameof(Path)); }
        = Path ?? throw new ArgumentNullException(nameof(Path));

    public bool Equals(FileSystemTarget? other) =>
        other is not null && (ReferenceEquals(this, other) || (IsDirectory == other.IsDirectory && Path.Equals(other.Path)));

    public override int GetHashCode() => HashCode.Combine(Path, IsDirectory);
}

/// <summary>A whole registry key. Equal by the physical canonical key (F-007): 32-bit view ≡ WOW6432Node.</summary>
public sealed record RegistryKeyTarget(RegistryPath Key) : FindingTarget
{
    public RegistryPath Key { get; init => field = value ?? throw new ArgumentNullException(nameof(Key)); }
        = Key ?? throw new ArgumentNullException(nameof(Key));

    public bool Equals(RegistryKeyTarget? other) => other is not null && (ReferenceEquals(this, other) || Key.Equals(other.Key));

    public override int GetHashCode() => Key.GetHashCode();
}

/// <summary>One value of a key; ValueName "" = the default value ("" and " " are legal names). Equal by key + name (ordinal ignore case).</summary>
public sealed record RegistryValueTarget(RegistryPath Key, string ValueName) : FindingTarget
{
    public RegistryPath Key { get; init => field = value ?? throw new ArgumentNullException(nameof(Key)); }
        = Key ?? throw new ArgumentNullException(nameof(Key));

    public string ValueName { get; init => field = value ?? throw new ArgumentNullException(nameof(ValueName)); }
        = ValueName ?? throw new ArgumentNullException(nameof(ValueName));

    public bool Equals(RegistryValueTarget? other) =>
        other is not null
        && (ReferenceEquals(this, other)
            || (Key.Equals(other.Key) && string.Equals(ValueName, other.ValueName, StringComparison.OrdinalIgnoreCase)));

    public override int GetHashCode() => HashCode.Combine(Key, StringComparer.OrdinalIgnoreCase.GetHashCode(ValueName));
}

/// <summary>
/// Reset of the handler of a file extension key that points to ProgId (S-16): the extension key itself stays. ProgId is non-empty.
/// Equal by key + ProgId (ordinal ignore case).
/// </summary>
public sealed record AssociationResetTarget(RegistryPath ExtensionKey, string ProgId) : FindingTarget
{
    public RegistryPath ExtensionKey { get; init => field = value ?? throw new ArgumentNullException(nameof(ExtensionKey)); }
        = ExtensionKey ?? throw new ArgumentNullException(nameof(ExtensionKey));

    public string ProgId { get; init => field = RequireIdentifier(value, nameof(ProgId)); } = RequireIdentifier(ProgId, nameof(ProgId));

    public bool Equals(AssociationResetTarget? other) =>
        other is not null
        && (ReferenceEquals(this, other)
            || (ExtensionKey.Equals(other.ExtensionKey) && string.Equals(ProgId, other.ProgId, StringComparison.OrdinalIgnoreCase)));

    public override int GetHashCode() => HashCode.Combine(ExtensionKey, StringComparer.OrdinalIgnoreCase.GetHashCode(ProgId));
}

/// <summary>A Windows service or driver, by name (ordinal ignore case).</summary>
public sealed record ServiceTarget(string ServiceName) : FindingTarget
{
    public string ServiceName { get; init => field = RequireIdentifier(value, nameof(ServiceName)); }
        = RequireIdentifier(ServiceName, nameof(ServiceName));

    public bool Equals(ServiceTarget? other) =>
        other is not null && (ReferenceEquals(this, other) || string.Equals(ServiceName, other.ServiceName, StringComparison.OrdinalIgnoreCase));

    public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(ServiceName);
}

/// <summary>A Task Scheduler task, by full path ("\Vendor\Task"), ordinal ignore case.</summary>
public sealed record ScheduledTaskTarget(string TaskPath) : FindingTarget
{
    public string TaskPath { get; init => field = RequireIdentifier(value, nameof(TaskPath)); } = RequireIdentifier(TaskPath, nameof(TaskPath));

    public bool Equals(ScheduledTaskTarget? other) =>
        other is not null && (ReferenceEquals(this, other) || string.Equals(TaskPath, other.TaskPath, StringComparison.OrdinalIgnoreCase));

    public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(TaskPath);
}

/// <summary>A Windows Firewall rule, by id — exact (ordinal) comparison.</summary>
public sealed record FirewallRuleTarget(string RuleId) : FindingTarget
{
    public string RuleId { get; init => field = RequireIdentifier(value, nameof(RuleId)); } = RequireIdentifier(RuleId, nameof(RuleId));

    public bool Equals(FirewallRuleTarget? other) =>
        other is not null && (ReferenceEquals(this, other) || string.Equals(RuleId, other.RuleId, StringComparison.Ordinal));

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(RuleId);
}
