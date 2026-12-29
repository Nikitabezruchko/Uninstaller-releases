namespace Uninstaller.Core.Abstractions;

public enum FirewallDirection
{
    In,
    Out,
}

/// <summary>Where a rule comes from. Only <see cref="Local"/> is ever offered; "cannot tell" is <see cref="Unknown"/> (fail closed).</summary>
public enum FirewallRuleSource
{
    /// <summary>A rule of the local store, proved so by the platform.</summary>
    Local,

    /// <summary>A rule managed by a policy (Group Policy / MDM).</summary>
    Policy,

    /// <summary>The origin could not be proved.</summary>
    Unknown,
}

/// <summary>
/// One firewall rule as read, raw: <see cref="ApplicationName"/> is the unexpanded text of the rule (never run, never resolved).
/// <see cref="Name"/> is the only address the system gives a rule by, and it is NOT unique.
/// </summary>
/// <param name="Allow">True for an allow rule, false for a block rule.</param>
/// <param name="Profiles">Bit mask of the profiles (domain 1, private 2, public 4; all = 0x7FFFFFFF); informational.</param>
/// <param name="HasPackage">The rule is bound to an app package (it is never proved by a path).</param>
public sealed record FirewallRuleDefinition(
    string Name,
    string? Description,
    string? ApplicationName,
    string? ServiceName,
    FirewallDirection Direction,
    bool Enabled,
    bool Allow,
    int Profiles,
    FirewallRuleSource Source,
    bool HasPackage = false);

/// <summary>The result of the pass over all rules: one rule never fails the others (F-037 FR-4). <see cref="Name"/> is set whenever it could be read,
/// even for a rule that cannot be read otherwise: it still counts for uniqueness (FR-2). Exactly one of <see cref="Definition"/> and <see cref="Error"/> is set.</summary>
public sealed record FirewallRuleRead(string? Name, FirewallRuleDefinition? Definition, IoErrorKind? Error);

/// <summary>
/// F-052 FR-2: EVERY parameter of a rule, as the system gives it (strings raw, never expanded). The copy of the rule in the quarantine
/// is made of exactly this; a rule is restored from exactly this. <see cref="Protocol"/> 256 = any.
/// </summary>
public sealed record FirewallRuleData(
    string Name,
    string? Description,
    string? ApplicationName,
    string? ServiceName,
    int Protocol,
    string? LocalPorts,
    string? RemotePorts,
    string? LocalAddresses,
    string? RemoteAddresses,
    string? IcmpTypesAndCodes,
    FirewallDirection Direction,
    IReadOnlyList<string> Interfaces,
    string? InterfaceTypes,
    bool Enabled,
    string? Grouping,
    int Profiles,
    bool EdgeTraversal,
    int EdgeTraversalOptions,
    bool Allow,
    string? LocalAppPackageId,
    string? LocalUserOwner,
    string? LocalUserAuthorizedList,
    string? RemoteUserAuthorizedList,
    string? RemoteMachineAuthorizedList,
    int SecureFlags);

/// <summary>One rule read in full: <see cref="Definition"/> is what the ownership checks use, <see cref="Data"/> is what is copied
/// (one read: what is checked is what is copied, S-14). <see cref="Unreadable"/> names the properties that could not be read.</summary>
public sealed record FirewallRuleDetails(FirewallRuleDefinition Definition, FirewallRuleData Data, IReadOnlyList<string> Unreadable);

/// <summary>The rules that carry a name (trimmed, without case): how many, and the full details of them (of no more than
/// <see cref="MaxRulesPerName"/>; a larger group is never acted on).</summary>
public sealed record FirewallRuleDetailsRead(int Matches, IReadOnlyList<FirewallRuleDetails> Rules)
{
    /// <summary>P-105: a name that more rules carry is never offered, removed or restored.</summary>
    public const int MaxRulesPerName = 32;

    /// <summary>The rule when exactly one carries the name.</summary>
    public FirewallRuleDetails? Details => Matches == 1 && Rules.Count == 1 ? Rules[0] : null;
}

public enum FirewallRemoveResult
{
    Removed,
    NotFound,

    /// <summary>The number of rules of the name is not the expected one: nothing was removed.</summary>
    Ambiguous,
}

public enum FirewallAddResult
{
    Created,

    /// <summary>The number of rules of that name (any store, enabled or not) is not the expected one: nothing was created.</summary>
    AlreadyExists,
}

/// <summary>
/// Windows Firewall (COM INetFwPolicy2). A rule that cannot be read is an entry with the error kind; a failure of the
/// whole pass is an exception (<see cref="SystemIoException"/>). Cancellation throws <see cref="OperationCanceledException"/>.
/// F-052 adds ONE removal and ONE creation of a rule (never rule groups, profile or general settings). Windows addresses a rule by its
/// name only, so P-105 removes rules that share a name one call at a time, and only when all of them are ours.
/// </summary>
public interface IFirewall
{
    /// <summary>EVERY rule of the policy, both directions, all profiles, enabled or not, allow and block, in ONE pass, with duplicates.</summary>
    Task<IReadOnlyList<FirewallRuleRead>> GetRulesAsync(CancellationToken ct);

    /// <summary>F-052: the full details of the rules of this name. A name that cannot be read on ANY entry makes the set unprovable: an exception.</summary>
    Task<FirewallRuleDetailsRead> GetRuleDetailsAsync(string name, CancellationToken ct);

    /// <summary>F-052: ONE removal by name, only if exactly <paramref name="expectedCount"/> rules carry it (the caller has proved that
    /// every one of them is ours). Called by <c>FirewallQuarantine</c> only, after a verified copy.</summary>
    Task<FirewallRemoveResult> RemoveAsync(string name, int expectedCount, CancellationToken ct);

    /// <summary>F-052: creates the rule from the copy as ONE rule (create only, never replaces or merges), only if exactly
    /// <paramref name="expectedExisting"/> rules carry its name (0 for a free name). Called by <c>FirewallRestore</c> only.</summary>
    Task<FirewallAddResult> AddAsync(FirewallRuleData data, int expectedExisting, CancellationToken ct);
}
