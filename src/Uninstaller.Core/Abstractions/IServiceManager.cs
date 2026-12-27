using System.Text.Json.Serialization;

namespace Uninstaller.Core.Abstractions;

/// <summary>Kind of a registered service by its SCM type (bit mask, not equality: 0x110 interactive is still own-process).</summary>
public enum ServiceKind
{
    /// <summary>A Win32 service in its own process (SERVICE_WIN32_OWN_PROCESS, also the per-user / interactive variants).</summary>
    OwnProcess,

    /// <summary>A Win32 service in a shared host process (svchost): its image proves nothing about the program.</summary>
    SharedProcess,

    /// <summary>A kernel or file-system driver (F-070).</summary>
    Driver,

    /// <summary>Anything else.</summary>
    Other,
}

/// <summary>A registered service seen in the list: system name (not the display name) and kind.</summary>
public sealed record ServiceListing(string Name, ServiceKind Kind);

/// <summary>The start configuration of one service. <see cref="BinaryPath"/> is the raw command line (never expanded, never run).</summary>
public sealed record ServiceConfiguration(string Name, ServiceKind Kind, string? BinaryPath);

/// <summary>The result of a batch read: one service never fails the others (F-032 FR-4).</summary>
public sealed record ServiceRead(string Name, ServiceConfiguration? Configuration, IoErrorKind? Error);

/// <summary>Runtime state of a service (the SCM "current state").</summary>
public enum ServiceRunState
{
    Unknown,
    Stopped,
    StartPending,
    StopPending,
    Running,
    ContinuePending,
    PausePending,
    Paused,
}

/// <summary>F-050: how a graceful stop ended.</summary>
public enum ServiceStopResult
{
    /// <summary>The service was running and the stop was confirmed.</summary>
    Stopped,

    /// <summary>It was stopped already.</summary>
    AlreadyStopped,

    /// <summary>The stop was not confirmed in time.</summary>
    TimedOut,

    /// <summary>The service does not accept a stop.</summary>
    Refused,

    /// <summary>The service does not exist (any more).</summary>
    NotFound,
}

/// <summary>F-050: the result of the delete call. A service with open handles stays, marked for deletion — read it again.</summary>
public enum ServiceDeleteResult
{
    Deleted,
    NotFound,
}

/// <summary>One recovery action of a service (SC_ACTION): type 0 none, 1 restart, 2 reboot, 3 run command.</summary>
public sealed record ServiceFailureAction(uint Type, uint DelayMs);

/// <summary>The failure (recovery) settings of a service.</summary>
public sealed record ServiceFailureSettings(
    uint ResetPeriodSeconds, string? RebootMessage, string? Command, IReadOnlyList<ServiceFailureAction> Actions, bool OnNonCrashFailures);

/// <summary>
/// F-050: everything needed to create the service again. NEVER holds a secret: the account is a name only, no password.
/// <see cref="Unrestorable"/> lists settings that exist but cannot be put back (the service is then never removed).
/// </summary>
public sealed record ServiceDetails(
    string Name,
    uint ServiceType,
    uint StartType,
    uint ErrorControl,
    string? BinaryPath,
    string? LoadOrderGroup,
    IReadOnlyList<string> Dependencies,
    string? Account,
    string? DisplayName,
    string? Description,
    bool DelayedAutoStart,
    uint SidType,
    IReadOnlyList<string> RequiredPrivileges,
    uint? PreshutdownTimeoutMs,
    ServiceFailureSettings? Failure,
    string? SecurityDescriptor,
    ServiceRunState State,
    IReadOnlyList<string> Unrestorable,
    bool MarkedForDeletion = false)
{
    /// <summary>In <see cref="Unrestorable"/>: the registry key of the service cannot be read, so it is not known either whether it is marked for deletion.</summary>
    public const string UnreadableKey = "Unreadable:Registry";

    [JsonIgnore]
    public ServiceKind Kind => ServiceTypes.KindOf(ServiceType);
}

/// <summary>SCM service type bits (SERVICE_WIN32_OWN_PROCESS = 0x10, SHARE = 0x20, INTERACTIVE = 0x100, drivers 0x1/0x2/0x8).</summary>
public static class ServiceTypes
{
    private const uint OwnProcessBit = 0x10;
    private const uint SharedProcessBit = 0x20;
    private const uint DriverMask = 0x0B;

    public static ServiceKind KindOf(uint type) =>
        (type & DriverMask) != 0 ? ServiceKind.Driver
        : (type & SharedProcessBit) != 0 ? ServiceKind.SharedProcess
        : (type & OwnProcessBit) != 0 ? ServiceKind.OwnProcess
        : ServiceKind.Other;

    /// <summary>Only a plain own-process service (also the interactive variant) can be re-created exactly; per-user templates cannot.</summary>
    public static bool IsPlainOwnProcess(uint type) => type is 0x10 or 0x110;

    /// <summary>Accounts that need no password to be created again: LocalSystem, the built-in service accounts, virtual accounts
    /// (NT SERVICE\x) and managed accounts (name ends with $). Everything else needs a secret that is never stored (AC-2).</summary>
    public static bool NeedsPassword(string? account)
    {
        if (string.IsNullOrWhiteSpace(account))
        {
            return false; // the SCM default is LocalSystem
        }

        var name = account.Trim();
        return !(name.Equals("LocalSystem", StringComparison.OrdinalIgnoreCase)
            || name.Equals(@"NT AUTHORITY\LocalService", StringComparison.OrdinalIgnoreCase)
            || name.Equals(@"NT AUTHORITY\NetworkService", StringComparison.OrdinalIgnoreCase)
            || name.Equals(@"NT AUTHORITY\System", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(@"NT SERVICE\", StringComparison.OrdinalIgnoreCase)
            || IsDomainManagedAccount(name));
    }

    /// <summary>A managed (gMSA-like) account: DOMAIN\name$ with a domain prefix. A local user with a $ in the name (".\bob$") has a
    /// password, so it is not accepted (a user of the very machine named like the machine is an accepted residual risk of the name check).</summary>
    private static bool IsDomainManagedAccount(string name)
    {
        var slash = name.IndexOf('\\', StringComparison.Ordinal);
        return slash > 0 && name.Length > slash + 2 && name.EndsWith('$') && name[..slash] != ".";
    }
}

/// <summary>F-050: what a create call could not apply after the service itself was created (empty = all applied).</summary>
public sealed record ServiceCreateResult(IReadOnlyList<string> NotApplied);

/// <summary>
/// F-032 / F-050: services and drivers (SCM). "Does not exist" is null; "cannot tell" (no access, failure) is a
/// <see cref="SystemIoException"/>. Cancellation throws <see cref="OperationCanceledException"/>. The write methods
/// (<see cref="StopAsync"/>, <see cref="DeleteAsync"/>, <see cref="CreateAsync"/>) are called only from the quarantine (S-12, architecture test).
/// </summary>
public interface IServiceManager
{
    /// <summary>Every registered service and driver, including stopped and disabled ones. A failure of the list is an exception.</summary>
    Task<IReadOnlyList<ServiceListing>> GetServicesAsync(CancellationToken ct);

    /// <summary>The configuration of ONE service by its system name; null when it no longer exists.</summary>
    Task<ServiceConfiguration?> GetConfigurationAsync(string name, CancellationToken ct);

    /// <summary>
    /// The configurations of several services in one pass (one handle of the manager in Platform). A service that cannot be read does
    /// not fail the others: its entry carries the error kind. The default asks one by one.
    /// </summary>
    async Task<IReadOnlyList<ServiceRead>> GetConfigurationsAsync(IReadOnlyList<string> names, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(names);
        var result = new List<ServiceRead>(names.Count);
        foreach (var name in names)
        {
            try
            {
                result.Add(new ServiceRead(name, await GetConfigurationAsync(name, ct).ConfigureAwait(false), null));
            }
            catch (SystemIoException e)
            {
                result.Add(new ServiceRead(name, null, e.Kind));
            }
        }

        return result;
    }

    /// <summary>F-050: the full configuration and the state of ONE service; null when it does not exist.</summary>
    Task<ServiceDetails?> GetDetailsAsync(string name, CancellationToken ct);

    /// <summary>F-050 FR-3: names of ALL services that depend on this one: a stopped one could not be started any more either.</summary>
    Task<IReadOnlyList<string>> GetDependentsAsync(string name, CancellationToken ct);

    /// <summary>F-050: a graceful stop (the control request, never a kill of the process); waits for the confirmation up to <paramref name="timeout"/>.</summary>
    Task<ServiceStopResult> StopAsync(string name, TimeSpan timeout, CancellationToken ct);

    /// <summary>F-050: the delete call of ONE service.</summary>
    Task<ServiceDeleteResult> DeleteAsync(string name, CancellationToken ct);

    /// <summary>F-050: creates a service (never starts it, never replaces one). A taken name is <see cref="IoErrorKind.AlreadyExists"/>.</summary>
    Task<ServiceCreateResult> CreateAsync(ServiceDetails details, CancellationToken ct);
}
