using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Safety;

namespace Uninstaller.Core.Scanning.Providers;

/// <summary>
/// F-031: single VALUES of the target in the shared registry places — App Paths (default value and "Path" of an entry whose exe
/// is the target's own), SharedDLLs (HKLM; counter exactly 1, no other registration), MuiCache and the Compatibility Assistant
/// Store (HKCU; exe path in the value name) — in HKCU and HKLM, both views, each physical value once. Only values are proposed, never a shared key or an App Paths entry (FR-1);
/// a registry link is never entered (FR-4); the owner is proved by a direct path binding (FR-5). Only PROPOSES; read-only. Stateless.
/// </summary>
public sealed class SharedRegistryValueProvider(
    IRegistry registry,
    IFileSystem files,
    ISystemEnvironment environment,
    PathNormalizer normalizer,
    RegistryValuePathReader values,
    ILogger<SharedRegistryValueProvider> log) : IFindingProvider
{
    private static readonly RegistryHive[] Hives = [RegistryHive.CurrentUser, RegistryHive.LocalMachine];
    private static readonly RegistryView[] Views = [RegistryView.Registry64, RegistryView.Registry32];

    public string Id => "registry-shared-values";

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
            log.LogInformation("Leftovers (shared registry values): no foreign-install index; nothing is proposed.");
            return [];
        }

        var scan = new ScanState(index, context.Safety, [.. context.ScannedTargets.Select(t => new Subject(t, index))]);
        var result = new List<Candidate>();
        var containers = new HashSet<RegistryPath>();
        foreach (var hive in Hives)
        {
            foreach (var view in Views)
            {
                ct.ThrowIfCancellationRequested();
                if (Container(hive, view, SharedRegistryLocations.AppPathsContainer, containers) is { } appPaths)
                {
                    ScanAppPaths(hive, view, appPaths, scan, result, ct);
                }

                if (Container(hive, view, SharedRegistryLocations.MuiCacheContainer, containers) is { } mui)
                {
                    ScanNamed(hive, view, mui, scan, result, ct);
                }

                if (hive == RegistryHive.CurrentUser
                    && Container(hive, view, SharedRegistryLocations.CompatibilityStoreContainer, containers) is { } store)
                {
                    ScanNamed(hive, view, store, scan, result, ct);
                }

                if (hive == RegistryHive.LocalMachine
                    && Container(hive, view, SharedRegistryLocations.SharedDllsContainer, containers) is { } shared)
                {
                    ScanNamed(hive, view, shared, scan, result, ct);
                }

                if (Container(hive, view, SharedRegistryLocations.CompatibilityLayersContainer, containers) is { } layers)
                {
                    ScanNamed(hive, view, layers, scan, result, ct);
                }
            }
        }

        return result;
    }

    // ---- App Paths (FR-2) ----

    private void ScanAppPaths(RegistryHive hive, RegistryView view, RegistryPath container, ScanState scan, List<Candidate> result, CancellationToken ct)
    {
        foreach (var name in Names(() => registry.GetSubKeyNames(hive, view, container.OriginalSubKey), container))
        {
            ct.ThrowIfCancellationRequested();
            var subKey = $@"{container.OriginalSubKey}\{name}";
            if (Entry(hive, view, subKey) is not { } entry || !scan.Seen.Add(new RegistryValueTarget(entry, string.Empty)))
            {
                continue;
            }

            try
            {
                var main = values.Read(registry.GetValue(hive, view, subKey, string.Empty));
                if (main.Length != 1 || !main[0].Value.EndsWith(@"\" + name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var storedNames = registry.GetValueNames(hive, view, subKey);
                foreach (var subject in scan.Subjects)
                {
                    if (!subject.OwnExes.Contains(main[0]) || !LinkFree(main[0]))
                    {
                        continue;
                    }

                    var source = $@"{entry}\";
                    result.Add(new Candidate(new RegistryValueTarget(entry, string.Empty), FindingGroup.Registry,
                        [Exe(subject, main[0], string.Empty, source, binding: null)], [main[0]]));

                    // "Path" only beside a confirmed own exe, and only when EVERY directory is inside a confirmed root (FR-2).
                    if (storedNames.FirstOrDefault(n => n.Equals("Path", StringComparison.OrdinalIgnoreCase)) is { } pathName
                        && PathCandidate(subject, entry, pathName, registry.GetValue(hive, view, subKey, pathName), scan) is { } pathCandidate)
                    {
                        result.Add(pathCandidate);
                    }
                }
            }
            catch (SystemIoException e)
            {
                log.LogInformation(e, "Leftovers (shared registry values): {Key} cannot be read ({Kind}); skipped.", entry, e.Kind);
            }
        }
    }

    private Candidate? PathCandidate(Subject subject, RegistryPath entry, string valueName, RegistryValue? value, ScanState scan)
    {
        if (SharedRegistryLocations.DirectoriesOf(value, normalizer) is not { } directories)
        {
            return null;
        }

        NormalizedPath? first = null;
        foreach (var directory in directories)
        {
            if (subject.FullRoots.FirstOrDefault(directory.IsSameOrDescendantOf) is not { } root || scan.Index.GetOwners(directory).HasForeign || !LinkFree(directory))
            {
                return null;
            }

            first ??= root;
        }

        var evidence = new Evidence(EvidenceKind.ValueReferencesInstallRoot, Confidence.High, subject.Target.Program, $@"{entry}\{valueName}",
            [new(EvidenceDataKeys.Root, first!.Value), new(EvidenceDataKeys.ValueName, valueName),
             new(EvidenceDataKeys.ReferencedPaths, string.Join('\n', directories.Select(d => d.Value))),
             new(EvidenceDataKeys.Binding, EvidenceDataKeys.BindingAll)]);
        return new Candidate(new RegistryValueTarget(entry, valueName), FindingGroup.Registry, [evidence], directories);
    }

    // ---- SharedDLLs (FR-3), MuiCache and the Compatibility Assistant Store (FR-2): the path is the value name ----

    private void ScanNamed(RegistryHive hive, RegistryView view, RegistryPath container, ScanState scan, List<Candidate> result, CancellationToken ct)
    {
        var location = SharedRegistryLocations.Classify(container);
        foreach (var name in Names(() => registry.GetValueNames(hive, view, container.OriginalSubKey), container))
        {
            ct.ThrowIfCancellationRequested();
            if (SharedRegistryLocations.PathFromName(container, name, normalizer) is not { } path
                || ((location is SharedLocation.MuiCache or SharedLocation.CompatibilityStore) && !path.Value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                || !scan.Seen.Add(new RegistryValueTarget(container, name)))
            {
                continue;
            }

            // The binding is decided in memory; the counter and the Windows Installer database are read only for a value of a target.
            var bound = scan.Subjects.Select(subject => NameEvidence(subject, path, name, $@"{container}\{name}")).OfType<Evidence>().ToList();
            if (bound.Count == 0)
            {
                continue;
            }

            try
            {
                var value = registry.GetValue(hive, view, container.OriginalSubKey, name);
                if (value is null
                    || (location == SharedLocation.SharedDlls && (value is not RegistryDWordValue { Value: 1 } || !SoleRegistration(scan, path, view, name))))
                {
                    continue;
                }

                if (location == SharedLocation.CompatibilityLayers
                    && (value is not RegistryStringValue || !ScanChecks.CompatibilityExeAbsent(files, environment, path, log)))
                {
                    continue;
                }

                foreach (var evidence in bound)
                {
                    if (location == SharedLocation.CompatibilityLayers || LinkFree(path))
                    {
                        result.Add(new Candidate(new RegistryValueTarget(container, name), FindingGroup.Registry, [evidence], [path]));
                    }
                }
            }
            catch (SystemIoException e)
            {
                log.LogInformation(e, "Leftovers (shared registry values): value '{Name}' of {Key} cannot be read ({Kind}); skipped.", name, container, e.Kind);
            }
        }
    }

    /// <summary>FR-5: the path in the value name is an own exe of the target or lies in its fully trusted root; otherwise null.</summary>
    private static Evidence? NameEvidence(Subject subject, NormalizedPath path, string name, string source) =>
        subject.OwnExes.Contains(path)
            ? Exe(subject, path, name, source, EvidenceDataKeys.BindingName)
            : subject.FullRoots.FirstOrDefault(path.IsSameOrDescendantOf) is { } root
                ? new Evidence(EvidenceKind.ValueReferencesInstallRoot, Confidence.High, subject.Target.Program, source,
                    [new(EvidenceDataKeys.Root, root.Value), new(EvidenceDataKeys.ValueName, name),
                     new(EvidenceDataKeys.ReferencedPaths, path.Value), new(EvidenceDataKeys.Binding, EvidenceDataKeys.BindingName)])
                : null;

    /// <summary>FR-3: the file is registered once (one view, one name) and is not a component of a Windows Installer product. A read
    /// failure or an unreadable installer database excludes the candidate.</summary>
    private bool SoleRegistration(ScanState scan, NormalizedPath path, RegistryView view, string name)
    {
        SharedFileData shared;
        try
        {
            shared = scan.Safety.GetSharedFileData(() => SharedFileData.Build(registry, normalizer, log));
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Leftovers (shared registry values): SharedDLLs cannot be read ({Kind}); no counter is proposed.", e.Kind);
            return false;
        }

        return shared.MsiAvailable
            && !shared.MsiClients.ContainsKey(path)
            && shared.SharedDlls.TryGetValue(path, out var entries)
            && entries is [var only]
            && only.View == view
            && only.ValueName.Equals(name, StringComparison.Ordinal);
    }

    private static Evidence Exe(Subject subject, NormalizedPath exe, string valueName, string source, string? binding)
    {
        var data = new List<KeyValuePair<string, string>> { new(EvidenceDataKeys.Exe, exe.Value), new(EvidenceDataKeys.ValueName, valueName) };
        if (binding is not null)
        {
            data.Add(new(EvidenceDataKeys.Binding, binding));
        }

        return new Evidence(EvidenceKind.ValueReferencesProgramExe, Confidence.High, subject.Target.Program, source, data);
    }

    // ---- links and readability (FR-4, FR-5, FR-6) ----

    /// <summary>FR-5, S-13: the bound path is not a file-system link and no ancestor of it is (the file system never follows one,
    /// so it reports LinkInPath). A missing path passes (the file may be gone after the uninstall); "cannot tell" rejects.</summary>
    private bool LinkFree(NormalizedPath path) => ScanChecks.LinkFree(files, path, log, "shared registry values");

    private RegistryPath? Container(RegistryHive hive, RegistryView view, string subKey, HashSet<RegistryPath> seen) =>
        ScanChecks.Container(registry, normalizer, log, "shared registry values", hive, view, subKey, seen);

    /// <summary>An App Paths entry: a real key (any link, even a System one, is skipped), or null.</summary>
    private RegistryPath? Entry(RegistryHive hive, RegistryView view, string subKey)
    {
        try
        {
            var info = registry.GetKeyInfo(hive, view, subKey);
            if (info is null || info.IsLink)
            {
                return null;
            }
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Leftovers (shared registry values): link state of {Hive}\\{Key} is unknown ({Kind}); skipped.", hive, subKey, e.Kind);
            return null;
        }

        var path = normalizer.NormalizeRegistryKey(hive, view, subKey, PathInputKind.Literal);
        return path.IsSuccess ? path.Value : null;
    }

    private IReadOnlyList<string> Names(Func<IReadOnlyList<string>> read, RegistryPath container)
    {
        try
        {
            return read();
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Leftovers (shared registry values): {Key} cannot be listed ({Kind}); skipped.", container, e.Kind);
            return [];
        }
    }

    private sealed class ScanState(ForeignInstallIndex index, SafetyContext safety, ImmutableArray<Subject> subjects)
    {
        public ForeignInstallIndex Index { get; } = index;

        public SafetyContext Safety { get; } = safety;

        public ImmutableArray<Subject> Subjects { get; } = subjects;

        public HashSet<RegistryValueTarget> Seen { get; } = [];
    }

    /// <summary>A target with its own exes and fully trusted roots (as F-030: an exe in a foreign root is not an anchor here).</summary>
    private sealed class Subject
    {
        public Subject(RemovalTarget target, ForeignInstallIndex index)
        {
            Target = target;
            FullRoots = [.. index.GetTargetRoots(target).Where(r => r.Trust == RootTrust.Full).Select(r => r.Root.Path)];
            OwnExes = [.. index.GetTargetExecutables(target).Where(exe =>
            {
                var owners = index.GetOwners(exe);
                return owners.Programs.Count == 0 || owners.HasTarget;
            })];
        }

        public RemovalTarget Target { get; }

        public ImmutableArray<NormalizedPath> FullRoots { get; }

        public HashSet<NormalizedPath> OwnExes { get; }
    }
}
