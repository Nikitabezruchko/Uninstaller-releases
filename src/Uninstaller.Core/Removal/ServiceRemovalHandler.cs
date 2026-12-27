using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Removal;

/// <summary>
/// F-050: removal and restore of a service. Removal: the ownership checks run on every fresh read (S-03, S-05, S-06, S-14, through
/// <see cref="ServiceLocations.Check"/> on the index of the run); the quarantine copies, stops and deletes in its fixed order.
/// Restore (F-040, order 60, like <c>RegistryRestore</c>, review P-18 О-2): see <see cref="ServiceRestore"/>.
/// </summary>
public sealed class ServiceRemovalHandler(
    IServiceManager services, IFileSystem files, ISystemEnvironment environment, PathNormalizer normalizer,
    ILogger<ServiceRemovalHandler> log) : IRemovalHandler, IRestoreHandler
{
    private const string Stopped = "ServiceStopped";

    /// <summary>For tests: how long a deleted service is waited for.</summary>
    internal TimeSpan GoneTimeout { get; init; } = ServiceQuarantine.GoneTimeout;

    public bool CanHandle(FindingTarget target) => target is ServiceTarget;

    public bool CanRestore(QuarantineItem item) => item.Kind == QuarantineItemKind.Service;

    // After files (10), registry keys (20) and values (30): a service needs its exe and its registry settings first (FR-5).
    public int RestoreOrder(QuarantineItem item) => 60;

    public Task<RestoreOutcome> RestoreAsync(RestoreAction action) =>
        ServiceRestore.ExecuteAsync(action, services);

    public async Task<RemovalOutcome> RemoveAsync(RemovalAction action, QuarantineSession session)
    {
        if (action.Target is not ServiceTarget target || action.Services is not { } checks)
        {
            return new(RemovalStatus.Skipped, "MissingSafetyData");
        }

        var result = await session.QuarantineServiceChecked(services, target.ServiceName,
            details => ServiceLocations.Check(action.Finding, details.Kind, details.BinaryPath, checks, files, environment, normalizer, log),
            ServiceQuarantine.StopTimeout, GoneTimeout);
        var detail = result.Stopped ? Stopped : null;
        RemovalOutcome outcome = result.Status switch
        {
            ServiceQuarantineStatus.Quarantined => new(RemovalStatus.Quarantined, Moved: 1),
            ServiceQuarantineStatus.Absent => new(RemovalStatus.AlreadyAbsent),
            ServiceQuarantineStatus.Refused => new(RemovalStatus.Skipped, result.Reason ?? "CheckFailed"),
            _ => new(RemovalStatus.Failed, result.Reason ?? "ServiceFailed"),
        };
        return outcome with { StopOperation = result.StopOperation, Detail = detail };
    }
}
