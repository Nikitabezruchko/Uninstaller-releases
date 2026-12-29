using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Removal;

/// <summary>
/// F-052: removal and restore of the firewall rules of one name. Removal: the ownership checks run on every fresh pass over ALL rules (S-03, S-05, S-06,
/// S-14, through <see cref="FirewallLocations.Check"/> on the index of the run — the only line of S-14 for rules, the guard does not look
/// at the exe); the quarantine copies every rule of the name, then removes ONLY those rules. Restore (F-040, order 40): see <see cref="FirewallRestore"/>.
/// </summary>
public sealed class FirewallRemovalHandler(
    IFirewall firewall, IFileSystem files, ISystemEnvironment environment, PathNormalizer normalizer,
    ILogger<FirewallRemovalHandler> log) : IRemovalHandler, IRestoreHandler
{
    public bool CanHandle(FindingTarget target) => target is FirewallRuleTarget;

    public bool CanRestore(QuarantineItem item) => item.Kind == QuarantineItemKind.FirewallRule;

    // FR-5 of F-052: after files (10), registry keys (20) and values (30): the program the rule names comes back first.
    public int RestoreOrder(QuarantineItem item) => 40;

    public Task<RestoreOutcome> RestoreAsync(RestoreAction action) =>
        FirewallRestore.ExecuteAsync(action, firewall);

    public async Task<RemovalOutcome> RemoveAsync(RemovalAction action, QuarantineSession session)
    {
        if (action.Target is not FirewallRuleTarget target || action.Services is not { } checks)
        {
            return new(RemovalStatus.Skipped, "MissingSafetyData");
        }

        var result = await session.QuarantineFirewallRuleChecked(firewall, target.RuleId,
            reads => FirewallLocations.Check(action.Finding, reads, checks, files, environment, normalizer, log));
        RemovalOutcome outcome = result.Status switch
        {
            FirewallQuarantineStatus.Quarantined => new(RemovalStatus.Quarantined, Moved: 1),
            FirewallQuarantineStatus.Absent => new(RemovalStatus.AlreadyAbsent),
            FirewallQuarantineStatus.Refused => new(RemovalStatus.Skipped, result.Reason ?? "CheckFailed"),
            _ => new(RemovalStatus.Failed, result.Reason ?? "FirewallFailed"),
        };
        return outcome with { StopOperation = result.StopOperation };
    }
}
