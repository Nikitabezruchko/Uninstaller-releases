using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Tests.Scanning.Providers;

/// <summary>
/// The question the removal handlers ask right before a removal (FR-5, S-14), without the removal: the object is read again and must
/// pass the same Check on a fresh index. False — not confirmed: changed, gone or unreadable.
/// </summary>
internal static class Reconfirm
{
    public static Task<bool> RunAsync(IFirewall firewall, IFileSystem files, ISystemEnvironment environment, PathNormalizer normalizer,
        ForeignInstallIndex index, Finding finding, ILogger log, CancellationToken ct) =>
        HoldsAsync(async () => FirewallLocations.Check(finding, await firewall.GetRulesAsync(ct), Checks(index), files, environment, normalizer, log));

    public static Task<bool> RunAsync(IServiceManager services, IFileSystem files, ISystemEnvironment environment, PathNormalizer normalizer,
        ForeignInstallIndex index, Finding finding, ILogger log, CancellationToken ct) =>
        HoldsAsync(async () => await services.GetConfigurationAsync(((ServiceTarget)finding.Target).ServiceName, ct) is { } fresh
            ? ServiceLocations.Check(finding, fresh.Kind, fresh.BinaryPath, Checks(index), files, environment, normalizer, log)
            : "Gone");

    public static Task<bool> RunAsync(ITaskScheduler tasks, IFileSystem files, ISystemEnvironment environment, PathNormalizer normalizer,
        ForeignInstallIndex index, Finding finding, ILogger log, CancellationToken ct) =>
        HoldsAsync(async () => await tasks.GetTaskAsync(((ScheduledTaskTarget)finding.Target).TaskPath, ct) is { } fresh
            ? TaskLocations.Check(finding, fresh, Checks(index), files, environment, normalizer, log)
            : "Gone");

    private static ServiceChecks Checks(ForeignInstallIndex index) => new(index, new OwnershipResolver(index, []), _ => false);

    private static async Task<bool> HoldsAsync(Func<Task<string?>> refusal)
    {
        try
        {
            return await refusal() is null;
        }
        catch (SystemIoException)
        {
            return false;
        }
    }
}
