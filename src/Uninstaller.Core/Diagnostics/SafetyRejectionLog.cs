using Microsoft.Extensions.Logging;
using Uninstaller.Core.Safety;

namespace Uninstaller.Core.Diagnostics;

/// <summary>Stage at which SafetyGuard rejected a candidate.</summary>
public enum SafetyStage
{
    Search,
    Recheck,
}

/// <summary>
/// One rejection by the guard (F-086 FR-9). <paramref name="Target"/> is a path or a registry key with the 32/64 view as the
/// caller has it; <paramref name="PathOwner"/> is filled for S-05.
/// </summary>
public sealed record SafetyRejection(
    SafetyRuleId Rule, SafetyStage Stage, string Target, string? ProviderId, string? TargetProgram, string? PathOwner);

/// <summary>The one schema of the "rejected" event; the pipeline and the executor (F-028, removal) call it for every rejection.</summary>
public static class SafetyRejectionLog
{
    public static readonly EventId EventId = new(1001, "SafetyRejection");

    public static void LogRejection(this ILogger log, SafetyRejection rejection)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(rejection);
        log.LogInformation(
            EventId,
            "Safety rejection {Rule} {Stage}: {Target}; provider={Provider}; program={Program}; owner={Owner}",
            rejection.Rule.ToCode(),
            rejection.Stage == SafetyStage.Search ? "search" : "recheck",
            rejection.Target,
            rejection.ProviderId ?? "-",
            rejection.TargetProgram ?? "-",
            rejection.PathOwner ?? "-");
    }
}
