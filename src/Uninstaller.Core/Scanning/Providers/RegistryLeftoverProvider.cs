using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Scanning.Providers;

/// <summary>
/// F-030: keys left by the targets in HKCU\Software and HKLM\SOFTWARE (both views, explicit; never HKCR, never HKU — E5): the first
/// level and the second level inside a publisher key of the target, plus the Uninstall keys of the targets and their related records
/// (exact paths from the anchors; foreign Uninstall records are never listed, FR-7). Microsoft, Classes, Policies, WOW6432Node and
/// RegisteredApplications are never listed (FR-1). A registry link or a key whose link state cannot be read is skipped (FR-2).
/// Only PROPOSES; read-only (GetSubKeyNames / GetKeyInfo / GetValueNames / GetValue / KeyExists). Stateless, thread-safe.
/// </summary>
public sealed class RegistryLeftoverProvider(
    IRegistry registry,
    IFileSystem fileSystem,
    ISystemEnvironment environment,
    PathNormalizer normalizer,
    RegistryValuePathReader values,
    ILogger<RegistryLeftoverProvider> log) : IFindingProvider
{
    internal static readonly HashSet<string> NeverListed = new(
        ["Microsoft", "Classes", "Policies", "WOW6432Node", "RegisteredApplications"],
        StringComparer.OrdinalIgnoreCase);

    internal static readonly (RegistryHive Hive, RegistryView View, string SubKey)[] Roots =
    [
        (RegistryHive.CurrentUser, RegistryView.Registry64, "Software"),
        (RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\WOW6432Node"),
        (RegistryHive.LocalMachine, RegistryView.Registry64, "SOFTWARE"),
        (RegistryHive.LocalMachine, RegistryView.Registry32, "SOFTWARE"),
    ];

    public string Id => "registry";

    public IReadOnlyList<FindingGroup> Groups { get; } = [FindingGroup.Registry];

    public Task<IReadOnlyList<Candidate>> ScanAsync(ScanContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Task.Run(() => Scan(context, ct), ct);
    }

    private IReadOnlyList<Candidate> Scan(ScanContext context, CancellationToken ct)
    {
        if (context.Index is not { } index)
        {
            log.LogInformation("Leftovers (registry): no foreign-install index; nothing is proposed.");
            return [];
        }

        var result = new List<Candidate>();
        var seen = new HashSet<RegistryPath>();
        var partial = new PartialNameRule(index);
        foreach (var (hive, view, subKey) in Roots)
        {
            ct.ThrowIfCancellationRequested();
            var root = normalizer.NormalizeRegistryKey(hive, view, subKey, PathInputKind.Literal);
            if (!root.IsSuccess || !seen.Add(root.Value))
            {
                continue; // the same physical key reached through another view
            }

            ScanRoot(hive, view, subKey, context, index, partial, result, ct);
        }

        // FR-1 p.3, AC-2: the Uninstall keys of the targets (and of their related records), exactly.
        foreach (var target in context.ScannedTargets)
        {
            foreach (var key in target.Anchors.UninstallKeys)
            {
                ct.ThrowIfCancellationRequested();

                // FR-2: the same link / readability check as for every other key.
                if (Key(key.Hive, RegistryView.Registry64, key.PhysicalSubKey, context) is not null)
                {
                    var evidence = new Evidence(EvidenceKind.UninstallEntryKey, Confidence.High, target.Program, key.ToString(), coversContents: true);
                    result.Add(new Candidate(new RegistryKeyTarget(key), FindingGroup.Registry, [evidence]));
                }
            }
        }

        // P-104: a settings key a program that stays declares is not proposed, whichever branch found it.
        var staying = context.Targets.All.Except(context.ScannedTargets);
        return new UnityClaims(index, staying, environment, fileSystem, normalizer, log, ct).Apply(result);
    }

    private void ScanRoot(RegistryHive hive, RegistryView view, string root, ScanContext context, ForeignInstallIndex index,
        PartialNameRule partial, List<Candidate> result, CancellationToken ct)
    {
        foreach (var name in SubKeys(hive, view, root, context) ?? [])
        {
            ct.ThrowIfCancellationRequested();
            if (NeverListed.Contains(name))
            {
                continue;
            }

            var subKey = $@"{root}\{name}";
            if (Key(hive, view, subKey, context) is not { } key)
            {
                continue;
            }

            IReadOnlyList<string>? children = null;
            foreach (var target in context.ScannedTargets)
            {
                if (Codes(target, name, key) is { } coded)
                {
                    result.Add(coded);
                }

                var found = target.Anchors.Name.Assess(name, NameSubject.RegistryKey, isStandardLocation: true);
                if (found is null)
                {
                    continue;
                }

                // S-10: a key found by a part of the name may be shared; only the target's keys inside are its own.
                var shared = partial.MayBeShared(target, found.Value, name, folder: null, () => children ??= SubKeys(hive, view, subKey, context));
                if (found.Value.Match.Kind != NameMatchKind.ExactPublisherName && !shared)
                {
                    // First level: one generic word of the name is not enough to tick the key (S-07).
                    var level = found.Value.Match.SingleWordVariantOnly ? found.Value with { Confidence = Confidence.Low } : found.Value;
                    result.Add(NameCandidate(target, hive, view, subKey, key, name, level, index, context));
                    continue;
                }

                // A publisher or a shared key: the second level.
                var inner = new List<Candidate>();
                var refused = false; // S-10: a subkey of the target's name that may be shared - the key never carries it away
                foreach (var childName in (children ??= SubKeys(hive, view, subKey, context)) ?? [])
                {
                    ct.ThrowIfCancellationRequested();
                    var childSubKey = $@"{subKey}\{childName}";
                    if (Key(hive, view, childSubKey, context) is not { } childKey)
                    {
                        continue;
                    }

                    if (Codes(target, childName, childKey) is { } childCoded)
                    {
                        inner.Add(childCoded);
                    }

                    if (target.Anchors.Name.Assess(childName, NameSubject.RegistryKey, isStandardLocation: true) is not { } childFound
                        || childFound.Match.Kind == NameMatchKind.ExactPublisherName)
                    {
                        continue;
                    }

                    if (partial.MayBeShared(target, childFound, childName, folder: null, () => SubKeys(hive, view, childSubKey, context)))
                    {
                        refused = true;
                    }
                    else if (!shared || PartialNameRule.IsFullName(target, childName))
                    {
                        inner.Add(NameCandidate(target, hive, view, childSubKey, childKey, childName,
                            shared ? childFound with { Confidence = Confidence.Low } : childFound, index, context));
                    }
                }

                if (inner.Count == 0)
                {
                    // P-93: the same rule as for folders.
                    if (!shared && !refused && partial.PublisherIsAlone(target, folder: null,
                        PublisherPlaces.Children(target.Anchors.Name, environment, fileSystem, registry, normalizer, log,
                            e => context.ReportReadFailure(FindingGroup.Registry, e))))
                    {
                        result.Add(FileLeftoverProvider.PublisherAlone(target, new RegistryKeyTarget(key), FindingGroup.Registry, name));
                    }

                    continue;
                }

                result.AddRange(inner);
                if (shared)
                {
                    result.Add(NameCandidate(target, hive, view, subKey, key, name, found.Value, index, context, shared: true)); // goes only when it is empty
                }
                else if (FileLeftoverProvider.PublisherEvidence(target, key.ToString(), name) is { } publisher)
                {
                    result.Add(new Candidate(new RegistryKeyTarget(key), FindingGroup.Registry, [publisher]));
                }
            }
        }
    }

    /// <summary>AC-9: the key name is a ProductCode or a PFN of the target — High.</summary>
    private static Candidate? Codes(RemovalTarget target, string name, RegistryPath key)
    {
        if (target.Anchors.ProductCodes.FirstOrDefault(c => c.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } code)
        {
            var evidence = new Evidence(EvidenceKind.MsiProductCode, Confidence.High, target.Program, key.ToString(), [new(EvidenceDataKeys.ProductCode, code)], coversContents: true);
            return new Candidate(new RegistryKeyTarget(key), FindingGroup.Registry, [evidence]);
        }

        if (target.Anchors.PackageFamilyNames.FirstOrDefault(p => p.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } pfn)
        {
            var evidence = new Evidence(EvidenceKind.PackageFamilyName, Confidence.High, target.Program, key.ToString(), [new(EvidenceDataKeys.PackageFamilyName, pfn)], coversContents: true);
            return new Candidate(new RegistryKeyTarget(key), FindingGroup.Registry, [evidence]);
        }

        return null;
    }

    /// <summary>Name evidence (Medium/Low, covering) + the paths in the values of the key itself (FR-5): inside a fully trusted root of
    /// the target or equal to its exe — High (AC-3); the paths go to S-06 (AC-5). Unexpanded values take no part (AC-12).</summary>
    private Candidate NameCandidate(RemovalTarget target, RegistryHive hive, RegistryView view, string subKey, RegistryPath key, string name,
        NameAssessment found, ForeignInstallIndex index, ScanContext context, bool shared = false)
    {
        var paths = new List<NormalizedPath>();
        var evidence = new List<Evidence>();
        var byValue = new List<(string Value, NormalizedPath Path)>();
        try
        {
            foreach (var valueName in registry.GetValueNames(hive, view, subKey))
            {
                foreach (var path in values.Read(registry.GetValue(hive, view, subKey, valueName)))
                {
                    byValue.Add((valueName, path));
                    if (!paths.Contains(path))
                    {
                        paths.Add(path);
                    }
                }
            }
        }
        catch (SystemIoException e)
        {
            context.ReportReadFailure(FindingGroup.Registry, e);
            log.LogInformation(e, "Leftovers (registry): values of {Key} [{View}] cannot be fully read ({Kind}).", key, view, e.Kind);
        }

        var joined = string.Join('\n', paths.Select(p => p.Value));
        var nameData = new List<KeyValuePair<string, string>>
        {
            found.EvidenceKind == EvidenceKind.NameToken
                ? new(EvidenceDataKeys.Tokens, string.Join(';', found.Match.MatchedTokens))
                : new(EvidenceDataKeys.Name, name),
        };
        if (paths.Count > 0)
        {
            nameData.Add(new(EvidenceDataKeys.ReferencedPaths, joined));
        }

        if (shared)
        {
            // S-10: the values prove nothing about the neighbours' keys inside; their paths still go to S-06.
            nameData.Add(new(EvidenceDataKeys.SharedFolder, "1"));
            var byName = new Evidence(found.EvidenceKind, found.Confidence, target.Program, key.ToString(), nameData);
            return new Candidate(new RegistryKeyTarget(key), FindingGroup.Registry, [byName], paths);
        }

        evidence.Add(new Evidence(found.EvidenceKind, found.Confidence, target.Program, key.ToString(), nameData, coversContents: true));

        var fullRoots = index.GetTargetRoots(target).Where(r => r.Trust == RootTrust.Full).Select(r => r.Root.Path).ToList();
        var ownExes = index.GetTargetExecutables(target).Where(exe =>
        {
            // P-11 safety-2 O-7: an exe in a foreign root (steam.exe for a game) is not an anchor of the target here.
            var owners = index.GetOwners(exe);
            return owners.Programs.Count == 0 || owners.HasTarget;
        }).ToHashSet();
        foreach (var (valueName, path) in byValue)
        {
            if (fullRoots.FirstOrDefault(path.IsSameOrDescendantOf) is { } root)
            {
                evidence.Add(new Evidence(EvidenceKind.ValueReferencesInstallRoot, Confidence.High, target.Program, $@"{key}\{valueName}",
                    [new(EvidenceDataKeys.Root, root.Value), new(EvidenceDataKeys.ValueName, valueName), new(EvidenceDataKeys.ReferencedPaths, joined)],
                    coversContents: true));
            }

            if (ownExes.Contains(path))
            {
                evidence.Add(new Evidence(EvidenceKind.ValueReferencesProgramExe, Confidence.High, target.Program, $@"{key}\{valueName}",
                    [new(EvidenceDataKeys.Exe, path.Value), new(EvidenceDataKeys.ValueName, valueName)], coversContents: true));
            }
        }

        return new Candidate(new RegistryKeyTarget(key), FindingGroup.Registry, evidence, paths);
    }

    /// <summary>null — the key cannot be read (not the same as "no subkeys", S-10).</summary>
    private IReadOnlyList<string>? SubKeys(RegistryHive hive, RegistryView view, string subKey, ScanContext context)
    {
        try
        {
            return registry.GetSubKeyNames(hive, view, subKey);
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
        {
            return []; // e.g. HKCU\Software\WOW6432Node is absent — not an error
        }
        catch (SystemIoException e)
        {
            context.ReportReadFailure(FindingGroup.Registry, e);
            log.LogInformation(e, "Leftovers (registry): {Hive}\\{Key} [{View}] cannot be listed ({Kind}); skipped.", hive, subKey, view, e.Kind);
            return null;
        }
    }

    /// <summary>FR-2: the normalized key, or null for a link, a key whose link state cannot be read, or a vanished key.</summary>
    private RegistryPath? Key(RegistryHive hive, RegistryView view, string subKey, ScanContext context)
    {
        try
        {
            var info = registry.GetKeyInfo(hive, view, subKey);
            if (info is null)
            {
                return null;
            }

            if (info.IsLink)
            {
                log.LogInformation("Leftovers (registry): {Hive}\\{Key} [{View}] is a registry link; not a candidate, not entered.", hive, subKey, view);
                return null;
            }
        }
        catch (SystemIoException e)
        {
            context.ReportReadFailure(FindingGroup.Registry, e);
            log.LogInformation(e, "Leftovers (registry): link state of {Hive}\\{Key} [{View}] is unknown ({Kind}); skipped.", hive, subKey, view, e.Kind);
            return null;
        }

        var path = normalizer.NormalizeRegistryKey(hive, view, subKey, PathInputKind.Literal);
        if (!path.IsSuccess)
        {
            log.LogInformation("Leftovers (registry): {Hive}\\{Key} [{View}] is not a key path ({Reason}); skipped.", hive, subKey, view, path.Reason);
            return null;
        }

        return path.Value;
    }
}
