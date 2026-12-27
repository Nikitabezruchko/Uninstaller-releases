using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Scanning;

/// <summary>The fresh program index of a removal run and the S-06 resolver built on it (F-050).</summary>
internal sealed record ServiceChecks(ForeignInstallIndex Index, OwnershipResolver Resolver);

/// <summary>
/// F-032: ONE definition of how the start command of a service is read and how its ownership is re-confirmed (FR-5), so the search and
/// the removal (F-050) cannot drift apart. The command is only PARSED, never run. Pure apart from the normalizer and the
/// read-only abstractions. Thread-safe.
/// </summary>
internal static class ServiceLocations
{
    // P-32 safety O-2: the SCM expands the ImagePath in the environment of LocalSystem, the normalizer in the one of the user:
    // these variables give different paths, so a command with them proves nothing.
    private static readonly string[] UserVariables =
        ["%LOCALAPPDATA%", "%APPDATA%", "%USERPROFILE%", "%TEMP%", "%TMP%", "%HOMEPATH%", "%HOMEDRIVE%", "%HOMESHARE%", "%ONEDRIVE%", "%ONEDRIVECONSUMER%", "%ONEDRIVECOMMERCIAL%", "%USERNAME%", "%USERDOMAIN%"];

    /// <summary>FR-2: the ONE executable of the raw command (ImagePath is REG_EXPAND_SZ: variables expanded once, an unknown one fails;
    /// quotes and arguments respected; an ambiguous path with spaces, a second ".exe" in the line, a per-user variable — null).</summary>
    public static NormalizedPath? ExeOf(string? command, PathNormalizer normalizer) =>
        string.IsNullOrWhiteSpace(command) || HasUserVariable(command)
            ? null
            : StartupLocations.ExecutableOf(new RegistryExpandStringValue(command), normalizer);

    /// <summary>S-06: the paths the ARGUMENTS mention — they never prove ownership, they only feed the conflict check.</summary>
    public static ImmutableArray<NormalizedPath> ArgumentPathsOf(string? command, PathNormalizer normalizer) =>
        string.IsNullOrWhiteSpace(command) ? [] : StartupLocations.ArgumentPathsOf(new RegistryExpandStringValue(command), normalizer);

    private static bool HasUserVariable(string command) =>
        UserVariables.Any(v => command.Contains(v, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The ownership checks of F-050 FR-1 on ONE read of the service (the fresh index of the run): the command is still byte-equal to
    /// the one of the finding and of an own-process service, its exe is no Windows file (S-03), binds to the owner, is no link nor behind
    /// one (S-13), has no foreign owner (S-05) and no other program claims it or the paths of its arguments (S-06).
    /// Null = still ours; otherwise the reason code. Never throws for a normal refusal; "cannot tell" is "CheckFailed".
    /// </summary>
    public static string? Check(Finding finding, ServiceKind kind, string? command, ServiceChecks checks, IFileSystem files,
        ISystemEnvironment environment, PathNormalizer normalizer, ILogger log)
    {
        ArgumentNullException.ThrowIfNull(finding);
        if (finding.Target is ServiceTarget shared
            && finding.Evidence.All(e => e.Kind != EvidenceKind.ServiceExecutable)
            && finding.Evidence.FirstOrDefault(e => e.Kind == EvidenceKind.AntiCheatShared) is { } antiCheat)
        {
            return CheckAntiCheat(finding, shared, antiCheat, kind, command, checks, files, environment, normalizer, log);
        }

        if (finding.Target is not ServiceTarget service
            || finding.Evidence.FirstOrDefault(e => e.Kind == EvidenceKind.ServiceExecutable) is not { } proof
            || !proof.Data.TryGetValue(EvidenceDataKeys.ServiceCommand, out var expected))
        {
            return "MissingSafetyData";
        }

        if (kind != ServiceKind.OwnProcess || !string.Equals(command, expected, StringComparison.Ordinal)
            || ExeOf(command, normalizer) is not { } exe || !ShortcutBinding.Binds(checks.Index, finding.Owner, exe))
        {
            return "ObjectChanged";
        }

        if (environment.GetKnownFolder(KnownFolder.Windows) is not { } folder
            || normalizer.Normalize(folder, PathInputKind.Literal) is not { IsSuccess: true } windows)
        {
            return "CheckFailed"; // S-03 cannot be judged: nothing goes
        }

        if (exe.IsSameOrDescendantOf(windows.Value))
        {
            return "S-03";
        }

        if (!ScanChecks.LinkFree(files, exe, log, "services") || !ScanChecks.TargetUsable(files, exe, log, "services"))
        {
            return "S-13";
        }

        // S-06: the arguments never prove ownership, but a file of another program in them blocks (the same as at the search).
        ImmutableArray<NormalizedPath> references = [exe, .. ArgumentPathsOf(command, normalizer)];
        if (references.Any(p => checks.Index.GetOwners(p).Programs.Any(o => o.Target is not null && o.Target != finding.Owner)))
        {
            return "S-05";
        }

        return checks.Resolver.FindConflicts(new ServiceTarget(service.ServiceName), finding.Confidence, references).IsEmpty ? null : "S-06";
    }

    /// <summary>
    /// F-070 FR-4: the same checks for a service of a shared anti-cheat folder. The folder is re-derived from the CATALOG (never taken from the
    /// finding): the service name and the folder must belong to the entry, the command is byte-equal to the one of the search, the service
    /// is own-process, its exe lies strictly inside the folder, is no Windows file (S-03), no link nor behind one (S-13) and is owned by no
    /// remaining program (S-05, S-06). Whether another game uses the anti-cheat is NOT re-checked here (F-070 "window between search and removal").
    /// </summary>
    private static string? CheckAntiCheat(Finding finding, ServiceTarget service, Evidence proof, ServiceKind kind, string? command, ServiceChecks checks,
        IFileSystem files, ISystemEnvironment environment, PathNormalizer normalizer, ILogger log)
    {
        if (!proof.Data.TryGetValue(EvidenceDataKeys.AntiCheat, out var id) || AntiCheatCatalog.Find(id) is not { } entry
            || !proof.Data.TryGetValue(EvidenceDataKeys.ServiceCommand, out var expected)
            || !proof.Data.TryGetValue(EvidenceDataKeys.Root, out var rootText))
        {
            return "MissingSafetyData";
        }

        if (kind != ServiceKind.OwnProcess || !string.Equals(command, expected, StringComparison.Ordinal)
            || !entry.Services.Contains(service.ServiceName, StringComparer.OrdinalIgnoreCase)
            || ExeOf(command, normalizer) is not { } exe
            || AntiCheatCatalog.ResolveFolders(entry, environment, normalizer).FirstOrDefault(f => string.Equals(f.Value, rootText, StringComparison.OrdinalIgnoreCase)) is not { } folder
            || !exe.IsDescendantOf(folder))
        {
            return "ObjectChanged";
        }

        if (environment.GetKnownFolder(KnownFolder.Windows) is not { } windowsFolder
            || normalizer.Normalize(windowsFolder, PathInputKind.Literal) is not { IsSuccess: true } windows)
        {
            return "CheckFailed";
        }

        if (exe.IsSameOrDescendantOf(windows.Value) || folder.IsSameOrDescendantOf(windows.Value))
        {
            return "S-03";
        }

        if (!ScanChecks.LinkFree(files, exe, log, "anti-cheat") || !ScanChecks.TargetUsable(files, exe, log, "anti-cheat"))
        {
            return "S-13";
        }

        ImmutableArray<NormalizedPath> references = [exe, .. ArgumentPathsOf(command, normalizer)];
        if (references.Any(p => checks.Index.GetOwners(p).Programs.Any(o => o.Target is null || o.Target != finding.Owner)))
        {
            return "S-05"; // a remaining program owns the exe or a path it mentions: the anti-cheat is not "shared leftovers" any more
        }

        return checks.Resolver.FindConflicts(new ServiceTarget(service.ServiceName), finding.Confidence, references).IsEmpty ? null : "S-06";
    }

    /// <summary>FR-5, S-14: does the ownership still hold? The service is read again; it must exist and pass <see cref="Check"/>
    /// (same command, own-process, S-03/S-05/S-06 on the given FRESH index). Any change, disappearance or read failure means "not confirmed".</summary>
    public static async Task<bool> ReconfirmAsync(IServiceManager services, IFileSystem files, ISystemEnvironment environment,
        PathNormalizer normalizer, ForeignInstallIndex index, Finding finding, ILogger log, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(finding);
        if (finding.Target is not ServiceTarget service)
        {
            return false;
        }

        try
        {
            return await services.GetConfigurationAsync(service.ServiceName, ct).ConfigureAwait(false) is { } fresh
                && Check(finding, fresh.Kind, fresh.BinaryPath, new ServiceChecks(index, new OwnershipResolver(index, [])), files, environment, normalizer, log) is null;
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Leftovers (services): service '{Name}' cannot be read again ({Kind}); the ownership is not confirmed.", service.ServiceName, e.Kind);
            return false;
        }
    }
}
