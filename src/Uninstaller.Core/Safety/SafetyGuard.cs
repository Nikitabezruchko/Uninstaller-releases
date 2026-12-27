using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Safety.Rules;
using Uninstaller.Core.Settings;

namespace Uninstaller.Core.Safety;

/// <summary>
/// The single point of S-03/S-04/S-13/S-19 (+ S-05/S-09 via additional rules), ADR-003, ADR-010 p.4. An ordered list of rules:
/// the built-in ones are created here and cannot be switched off by configuration; additional <see cref="ISafetyRule"/>s come
/// from DI and run after them in <see cref="Evaluate(FindingTarget, SafetyContext)"/> AND <see cref="Recheck"/> (S-14).
/// Fail-closed: never throws for a target (only ArgumentNullException for null arguments), any failure is a rejection
/// CheckFailed. Never changes anything. Thread-safe; the constructor does no I/O.
/// </summary>
public sealed class SafetyGuard : ISafetyGuard
{
    private const string DefaultQuarantineFolderName = AppSettings.DefaultQuarantineFolderName;

    private readonly GuardServices _services;
    private readonly ISafetyRule[] _rules;
    private readonly int _builtInRuleCount;
    private readonly ILogger<SafetyGuard> _logger;

    public SafetyGuard(
        PathNormalizer normalizer,
        ISystemEnvironment environment,
        IFileSystem fileSystem,
        IRegistry registry,
        ISettingsStore settings,
        IEnumerable<ISafetyRule> additionalRules,
        ILogger<SafetyGuard> logger)
    {
        ArgumentNullException.ThrowIfNull(normalizer);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(additionalRules);
        ArgumentNullException.ThrowIfNull(logger);

        _logger = logger;
        _services = new GuardServices(normalizer, environment, fileSystem, registry, settings, logger);
        var additional = additionalRules.ToArray();
        if (additional.Any(rule => rule is null))
        {
            throw new ArgumentException("An additional safety rule is null.", nameof(additionalRules));
        }

        // Order matters: the first rejection wins (design §5.1).
        ISafetyRule[] builtIn =
        [
            new NormalizationRule(),
            new ProtectedPathRule(_services),
            new DriveAliasRule(_services),
            new FileSystemWalkRule(_services),
            new ProtectedRegistryRule(),
            new RegistryLinkRule(_services),
        ];
        _builtInRuleCount = builtIn.Length;
        _rules = [.. builtIn, .. additional];
    }

    /// <summary>Search-time check (FR-1). May use the caches of <paramref name="context"/> (one context per scan).</summary>
    public SafetyVerdict Evaluate(FindingTarget target, SafetyContext context) => Run(target, context, isRecheck: false);

    /// <summary>Raw data of a provider: normalized here (an S-19 refusal is a verdict), then as <see cref="Evaluate(FindingTarget, SafetyContext)"/>.</summary>
    public SafetyVerdict Evaluate(TargetRequest request, SafetyContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        FindingTarget target;
        try
        {
            var normalized = Normalize(request);
            if (normalized.Rejection is { } rejection)
            {
                return Report(rejection, Describe(request));
            }

            target = normalized.Target!;
        }
        catch (Exception e)
        {
            return Report(SafetyVerdict.Reject(SafetyRuleId.S19, SafetyReason.CheckFailed, SubjectOf(e)), Describe(request), e);
        }

        return Run(target, context, isRecheck: false);
    }

    /// <summary>Check right before removal (S-14, FR-3): every rule again, everything read afresh, no cache of the context.</summary>
    public SafetyVerdict Recheck(FindingTarget target, SafetyContext context) => Run(target, context, isRecheck: true);

    /// <summary>F-082 FR-8: as Evaluate, but S-05 does not object to roots of other programs inside the folder (see the interface).</summary>
    public SafetyVerdict EvaluateContainer(FileSystemTarget folder, SafetyContext context) =>
        Run(folder, context, isRecheck: false, allowsContainedRoots: folder?.IsDirectory == true);

    /// <summary>
    /// FR-23: may the folder be the quarantine folder of the system volume (F-062 settings window; F-038 before using the
    /// current folder). Text input. Always reads afresh. S-19/S-03/S-13 apply to the current and previous folders too.
    /// </summary>
    public SafetyVerdict ValidateQuarantineFolder(string candidate)
    {
        var description = candidate ?? "<null>";
        try
        {
            return Report(ValidateQuarantineFolderCore(candidate), description);
        }
        catch (Exception e)
        {
            return Report(SafetyVerdict.Reject(SafetyRuleId.S03, SafetyReason.CheckFailed, SubjectOf(e)), description, e);
        }
    }

    private SafetyVerdict Run(FindingTarget target, SafetyContext context, bool isRecheck, bool allowsContainedRoots = false)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(context);

        var current = SafetyRuleId.S19;
        FindingTarget? normalized = null;
        try
        {
            var renormalized = Renormalize(target, isRecheck && context.IsRestore);
            if (renormalized.Rejection is { } rejection)
            {
                return Report(rejection, Describe(target));
            }

            normalized = renormalized.Target!;
            var check = new SafetyCheck(normalized, context, isRecheck, allowsContainedRoots);
            var link = TargetLinkKind.None;
            for (var i = 0; i < _rules.Length; i++)
            {
                var rule = _rules[i];
                current = rule.Id;
                var verdict = rule.Check(check);
                if (verdict is null)
                {
                    continue;
                }

                if (!verdict.IsAllowed)
                {
                    return Report(verdict with { Target = normalized }, Describe(normalized));
                }

                // Only built-in rules may mark the target as a link (ISafetyRule contract); an additional rule's Allow is "no objection".
                if (i < _builtInRuleCount && verdict.TargetLink != TargetLinkKind.None)
                {
                    link = verdict.TargetLink;
                }
            }

            return Report(SafetyVerdict.Allow(normalized, link), Describe(normalized));
        }
        catch (Exception e)
        {
            var failed = SafetyVerdict.Reject(current, SafetyReason.CheckFailed, SubjectOf(e)) with { Target = normalized };
            return Report(failed, Describe(normalized ?? target), e);
        }
    }

    /// <summary>Step 1 of both operations: the path is normalized again (FR-3, FR-8).</summary>
    private (FindingTarget? Target, SafetyVerdict? Rejection) Renormalize(FindingTarget target, bool restore)
    {
        var normalizer = _services.Normalizer;
        switch (target)
        {
            case FileSystemTarget file:
                if (restore && PathNormalizer.RestorePath(file.Path.Value) is { } literal)
                {
                    return (file with { Path = literal }, null);
                }

                var path = normalizer.Normalize(file.Path.Value, PathInputKind.Literal);
                return path.IsSuccess ? (file with { Path = path.Value }, null) : (null, NotNormalizable(path.Reason));
            case RegistryKeyTarget key:
                var keyPath = Again(key.Key);
                return keyPath.IsSuccess ? (key with { Key = keyPath.Value }, null) : (null, NotNormalizable(keyPath.Reason));
            case RegistryValueTarget value:
                var valueKey = Again(value.Key);
                return valueKey.IsSuccess ? (value with { Key = valueKey.Value }, null) : (null, NotNormalizable(valueKey.Reason));
            case AssociationResetTarget reset:
                var extension = Again(reset.ExtensionKey);
                return extension.IsSuccess ? (reset with { ExtensionKey = extension.Value }, null) : (null, NotNormalizable(extension.Reason));
            case ServiceTarget or ScheduledTaskTarget or FirewallRuleTarget:
                return (target, null);
            default:
                return (null, SafetyVerdict.Reject(SafetyRuleId.S19, SafetyReason.CheckFailed, target.GetType().Name));
        }

        // The same canonical (physical) key; the original view and spelling are kept for display.
        NormalizationResult<RegistryPath> Again(RegistryPath key) =>
            normalizer.NormalizeRegistryKey(key.Hive, key.OriginalView, key.OriginalSubKey, PathInputKind.Literal);
    }

    private (FindingTarget? Target, SafetyVerdict? Rejection) Normalize(TargetRequest request)
    {
        var normalizer = _services.Normalizer;
        switch (request)
        {
            case TargetRequest.File file:
                var path = normalizer.Normalize(file.Path, file.InputKind);
                return path.IsSuccess ? (new FileSystemTarget(path.Value, file.IsDirectory), null) : (null, NotNormalizable(path.Reason));
            case TargetRequest.RegistryKey key:
                var keyPath = normalizer.NormalizeRegistryKey(key.KeyPath, key.View, key.InputKind);
                return keyPath.IsSuccess ? (new RegistryKeyTarget(keyPath.Value), null) : (null, NotNormalizable(keyPath.Reason));
            case TargetRequest.RegistryValue value:
                var valueKey = normalizer.NormalizeRegistryKey(value.KeyPath, value.View, value.InputKind);
                return valueKey.IsSuccess
                    ? (new RegistryValueTarget(valueKey.Value, value.ValueName), null)
                    : (null, NotNormalizable(valueKey.Reason));
            case TargetRequest.AssociationReset reset:
                var extension = normalizer.NormalizeRegistryKey(reset.ExtensionKeyPath, reset.View, reset.InputKind);
                if (!extension.IsSuccess)
                {
                    return (null, NotNormalizable(extension.Reason));
                }

                // The target rejects an empty ProgId (F-009 FR-2): a verdict here, not an exception (P-04 design §3.3).
                return string.IsNullOrWhiteSpace(reset.ProgId)
                    ? (null, SafetyVerdict.Reject(SafetyRuleId.S04, SafetyReason.InvalidAssociationReset, extension.Value.ToString()))
                    : (new AssociationResetTarget(extension.Value, reset.ProgId), null);
            case TargetRequest.Service service:
                return string.IsNullOrWhiteSpace(service.ServiceName) ? (null, EmptyIdentifier()) : (new ServiceTarget(service.ServiceName), null);
            case TargetRequest.ScheduledTask task:
                return string.IsNullOrWhiteSpace(task.TaskPath) ? (null, EmptyIdentifier()) : (new ScheduledTaskTarget(task.TaskPath), null);
            case TargetRequest.FirewallRule rule:
                return string.IsNullOrWhiteSpace(rule.RuleId) ? (null, EmptyIdentifier()) : (new FirewallRuleTarget(rule.RuleId), null);
            default:
                return (null, SafetyVerdict.Reject(SafetyRuleId.S19, SafetyReason.CheckFailed, request.GetType().Name));
        }
    }

    private SafetyVerdict ValidateQuarantineFolderCore(string? candidate)
    {
        var normalized = _services.Normalizer.Normalize(candidate, PathInputKind.Text);
        if (!normalized.IsSuccess)
        {
            return NotNormalizable(normalized.Reason);
        }

        var path = normalized.Value;
        var systemDriveRaw = _services.Environment.GetKnownFolder(KnownFolder.SystemDrive);
        var systemDrive = systemDriveRaw is null ? null : _services.Normalizer.Normalize(systemDriveRaw, PathInputKind.Literal).Value;
        if (systemDrive is null)
        {
            return SafetyVerdict.Reject(SafetyRuleId.S03, SafetyReason.CheckFailed, nameof(KnownFolder.SystemDrive));
        }

        if (path.IsUnc || !path.RootValue.Equals(systemDrive.RootValue, StringComparison.OrdinalIgnoreCase))
        {
            return SafetyVerdict.Reject(SafetyRuleId.S03, SafetyReason.NotOnSystemVolume, systemDrive.RootValue);
        }

        var quarantine = _services.BuildQuarantineFolders(_services.Settings.Current).Folders;
        var defaultFolder = _services.Normalizer.Normalize(systemDrive.RootValue + DefaultQuarantineFolderName, PathInputKind.Literal).Value;
        var target = new FileSystemTarget(path, IsDirectory: true);

        // FR-23 exception: back to the current, a previous or the default folder lifts ONLY condition 6 (inside a quarantine
        // folder / a marker in an ancestor) — and for the default folder only the "$*" volume-root row. Conditions 1–5
        // (S-19, S-03, S-13) always apply: a corrupted settings.json must not make C:\Windows a quarantine (AC-47).
        var isReturn = quarantine.Contains(path) || path.Equals(defaultFolder);

        // Condition 6.
        if (!isReturn && quarantine.FirstOrDefault(path.IsDescendantOf) is { } outer)
        {
            return SafetyVerdict.Reject(SafetyRuleId.S03, SafetyReason.InsideQuarantine, outer.Value);
        }

        // Conditions 3, 4.
        var protectedPaths = _services.BuildProtectedPaths();
        if (protectedPaths.MissingRequired is { } missing)
        {
            return SafetyVerdict.Reject(SafetyRuleId.S03, SafetyReason.CheckFailed, missing);
        }

        if (path.IsVolumeRoot)
        {
            return SafetyVerdict.Reject(SafetyRuleId.S03, SafetyReason.ProtectedFolder, path.Value);
        }

        if (protectedPaths.Match(path, exemptRootDollarFolder: path.Equals(defaultFolder)) is { } match)
        {
            return SafetyVerdict.Reject(SafetyRuleId.S03, match.Reason, match.Subject);
        }

        // An ancestor of another quarantine folder (condition 3: quarantine folders are FR-10 paths). Strict: never itself.
        if (quarantine.FirstOrDefault(path.IsAncestorOf) is { } inner)
        {
            return SafetyVerdict.Reject(SafetyRuleId.S03, SafetyReason.ProtectedFolder, inner.Value);
        }

        // Condition 5 (S-13), and the marker part of condition 6 unless returning.
        return WalkQuarantineCandidate(path, checkMarker: !isReturn) ?? SafetyVerdict.Allow(target);
    }

    /// <summary>FR-23: no reparse point on the existing path (S-13), the folder itself not a link, no marker in an ancestor.</summary>
    private SafetyVerdict? WalkQuarantineCandidate(NormalizedPath path, bool checkMarker)
    {
        var segments = path.Segments;
        for (var i = 0; i < segments.Count; i++)
        {
            var listing = DirectoryListing.Load(_services.FileSystem, path.Prefix(i).Value);
            switch (listing.Error)
            {
                case null:
                    break;
                case IoErrorKind.NotFound:
                    return null;
                case IoErrorKind.WrongEntryType:
                    return SafetyVerdict.Reject(SafetyRuleId.S13, SafetyReason.ReparsePointInPath, listing.Path);
                default:
                    return SafetyVerdict.Reject(SafetyRuleId.S13, SafetyReason.CheckFailed, listing.Path);
            }

            if (checkMarker && listing.Marker is { } marker)
            {
                return SafetyVerdict.Reject(SafetyRuleId.S03, SafetyReason.InsideQuarantine, marker.Path);
            }

            var matches = listing.Find(segments[i]);
            if (matches.Count == 0)
            {
                return null;
            }

            if (matches.Count > 1)
            {
                return SafetyVerdict.Reject(SafetyRuleId.S19, SafetyReason.AmbiguousCaseName, matches[0].Path);
            }

            var entry = matches[0];
            if (entry.IsReparsePoint)
            {
                return i < segments.Count - 1
                    ? SafetyVerdict.Reject(SafetyRuleId.S13, SafetyReason.ReparsePointInPath, entry.Path)
                    : SafetyVerdict.Reject(SafetyRuleId.S13, SafetyReason.TargetIsReparsePoint, entry.Path);
            }

            if (!entry.IsDirectory)
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>FR-5: every rejection is logged (CheckFailed as a warning, with the exception); allowed — Debug only.</summary>
    private SafetyVerdict Report(SafetyVerdict verdict, string target, Exception? exception = null)
    {
        if (verdict.IsAllowed)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Safety: allowed {Target} (link: {Link}).", target, verdict.TargetLink);
            }

            return verdict;
        }

        var level = verdict.Reason == SafetyReason.CheckFailed ? LogLevel.Warning : LogLevel.Information;
        _logger.Log(
            level,
            exception,
            "Safety: {Rule} rejected {Target}: {Reason} {PathReason} (subject: {Subject}).",
            verdict.Rule?.ToCode(),
            target,
            verdict.Reason,
            verdict.PathReason == PathRejectReason.None ? string.Empty : verdict.PathReason.ToString(),
            verdict.Subject);
        return verdict;
    }

    private static SafetyVerdict NotNormalizable(PathRejectReason reason) =>
        SafetyVerdict.Reject(SafetyRuleId.S19, SafetyReason.NotNormalizable) with { PathReason = reason };

    private static SafetyVerdict EmptyIdentifier() => SafetyVerdict.Reject(SafetyRuleId.S19, SafetyReason.EmptyIdentifier);

    private static string? SubjectOf(Exception e) => (e as SystemIoException)?.Target;

    private static string Describe(FindingTarget target) => target switch
    {
        FileSystemTarget file => file.Path.Value,
        RegistryKeyTarget key => key.Key.ToString(),
        RegistryValueTarget value => $"{value.Key} value '{value.ValueName}'",
        AssociationResetTarget reset => $"{reset.ExtensionKey} handler '{reset.ProgId}'",
        ServiceTarget service => $"service '{service.ServiceName}'",
        ScheduledTaskTarget task => $"task '{task.TaskPath}'",
        FirewallRuleTarget rule => $"firewall rule '{rule.RuleId}'",
        _ => target.GetType().Name,
    };

    private static string Describe(TargetRequest request) => request switch
    {
        TargetRequest.File file => $"'{file.Path}'",
        TargetRequest.RegistryKey key => $"'{key.KeyPath}' [{key.View}]",
        TargetRequest.RegistryValue value => $"'{value.KeyPath}' [{value.View}] value '{value.ValueName}'",
        TargetRequest.AssociationReset reset => $"'{reset.ExtensionKeyPath}' [{reset.View}] handler '{reset.ProgId}'",
        TargetRequest.Service service => $"service '{service.ServiceName}'",
        TargetRequest.ScheduledTask task => $"task '{task.TaskPath}'",
        TargetRequest.FirewallRule rule => $"firewall rule '{rule.RuleId}'",
        _ => request.GetType().Name,
    };
}
