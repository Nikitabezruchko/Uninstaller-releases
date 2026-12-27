using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Scanning.Providers;

/// <summary>
/// F-034: startup entries of the target — values of Run/RunOnce (HKCU and HKLM, both views) whose command has ONE unambiguous own
/// executable (FR-1), .lnk placed directly in the user's and the common Startup folder (FR-2) — and the StartupApproved marks that pair
/// UNAMBIGUOUSLY with a source found in the same search (same scope, kind and name; RunOnce never pairs, FR-3). A mark is never offered
/// alone. The owner is proved by a direct path binding (FR-5, as F-035). Only PROPOSES; read-only; starts nothing. Stateless.
/// </summary>
public sealed class StartupLeftoverProvider(
    IRegistry registry,
    IFileSystem files,
    ISystemEnvironment environment,
    PathNormalizer normalizer,
    ILogger<StartupLeftoverProvider> log) : IFindingProvider
{
    private const string Area = "startup";
    private static readonly RegistryHive[] Hives = [RegistryHive.CurrentUser, RegistryHive.LocalMachine];
    private static readonly RegistryView[] Views = [RegistryView.Registry64, RegistryView.Registry32];

    public string Id => "startup";

    public IReadOnlyList<FindingGroup> Groups { get; } = [FindingGroup.Startup];

    public Task<IReadOnlyList<Candidate>> ScanAsync(ScanContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Task.Run(() => Scan(context, ct), ct);
    }

    private IReadOnlyList<Candidate> Scan(ScanContext context, CancellationToken ct)
    {
        if (context.Index is not { } index)
        {
            log.LogInformation("Leftovers (startup): no foreign-install index; nothing is proposed.");
            return [];
        }

        var result = new List<Candidate>();
        var sources = new List<Source>();
        ScanRun(context, index, result, sources, ct);
        ScanStartupFolders(context, index, result, sources, ct);
        ScanMarks(sources, result, ct);
        return result;
    }

    // ---- Run / RunOnce (FR-1) ----

    private void ScanRun(ScanContext context, ForeignInstallIndex index, List<Candidate> result, List<Source> sources, CancellationToken ct)
    {
        var containers = new HashSet<RegistryPath>();
        foreach (var hive in Hives)
        {
            foreach (var view in Views)
            {
                foreach (var (subKey, pairable) in new[] { (StartupLocations.RunContainer, true), (StartupLocations.RunOnceContainer, false) })
                {
                    ct.ThrowIfCancellationRequested();
                    if (ScanChecks.Container(registry, normalizer, log, Area, hive, view, subKey, containers) is not { } container)
                    {
                        continue;
                    }

                    var kind = view == RegistryView.Registry64 ? StartupMarkKind.Run : StartupMarkKind.Run32;
                    var pairs = pairable && container.PhysicalSubKey.Equals(StartupLocations.SourceKeyOf(hive, kind), StringComparison.OrdinalIgnoreCase);
                    foreach (var name in Names(() => registry.GetValueNames(hive, view, container.OriginalSubKey), container))
                    {
                        ct.ThrowIfCancellationRequested();
                        ScanRunValue(context, index, hive, view, container, name, pairs ? kind : null, result, sources);
                    }
                }
            }
        }
    }

    private void ScanRunValue(ScanContext context, ForeignInstallIndex index, RegistryHive hive, RegistryView view, RegistryPath container,
        string name, StartupMarkKind? kind, List<Candidate> result, List<Source> sources)
    {
        if (name.Length == 0)
        {
            return;
        }

        try
        {
            var raw = registry.GetValue(hive, view, container.OriginalSubKey, name);
            if (StartupLocations.ExecutableOf(raw, normalizer) is not { } exe)
            {
                return;
            }

            foreach (var target in Bound(context, index, exe))
            {
                var own = index.GetTargetExecutables(target).Contains(exe);
                var data = new List<KeyValuePair<string, string>> { new(EvidenceDataKeys.ValueName, name) };
                if (own)
                {
                    data.Insert(0, new(EvidenceDataKeys.Exe, exe.Value));
                }
                else
                {
                    var root = index.GetTargetRoots(target).First(r => r.Trust == RootTrust.Full && exe.IsDescendantOf(r.Root.Path)).Root.Path;
                    data.Insert(0, new(EvidenceDataKeys.Root, root.Value));
                    data.Add(new(EvidenceDataKeys.ReferencedPaths, exe.Value));
                }

                data.Add(new(EvidenceDataKeys.Binding, EvidenceDataKeys.BindingCommand));
                var evidence = new Evidence(own ? EvidenceKind.ValueReferencesProgramExe : EvidenceKind.ValueReferencesInstallRoot, Confidence.High,
                    target.Program, $@"{container}\{name}", data);
                var found = new RegistryValueTarget(container, name);
                result.Add(new Candidate(found, FindingGroup.Startup, [evidence], [exe, .. StartupLocations.ArgumentPathsOf(raw, normalizer)])); // S-06: arguments too
                if (kind is { } k)
                {
                    sources.Add(new(hive, k, name, target, exe, container.PhysicalSubKey));
                }
            }
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Leftovers (startup): value '{Name}' of {Key} cannot be read ({Kind}); skipped.", name, container, e.Kind);
        }
    }

    // ---- Startup folders (FR-2) ----

    private void ScanStartupFolders(ScanContext context, ForeignInstallIndex index, List<Candidate> result, List<Source> sources, CancellationToken ct)
    {
        var seen = new HashSet<NormalizedPath>();
        foreach (var hive in Hives)
        {
            if (environment.GetKnownFolder(StartupLocations.StartupFolderOf(hive)) is not { } raw || Normalize(raw) is not { } folder)
            {
                log.LogInformation("Leftovers (startup): the Startup folder of {Scope} is unknown; not searched.", hive);
                continue;
            }

            IReadOnlyList<FileSystemEntry> entries;
            try
            {
                entries = files.EnumerateDirectory(folder.Value);
            }
            catch (SystemIoException e)
            {
                log.LogInformation(e, "Leftovers (startup): {Folder} cannot be listed ({Kind}); skipped.", folder, e.Kind);
                continue;
            }

            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.IsDirectory || entry.IsReparsePoint || !entry.Name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                    || entry.Length > ShortcutFile.MaxLength || Normalize(entry.Path) is not { } path || !seen.Add(path))
                {
                    continue; // only a regular .lnk directly in the folder; a link is never read (S-13)
                }

                ScanShortcut(context, index, hive, entry, path, result, sources);
            }
        }
    }

    private void ScanShortcut(ScanContext context, ForeignInstallIndex index, RegistryHive hive, FileSystemEntry entry, NormalizedPath path,
        List<Candidate> result, List<Source> sources)
    {
        string? stored;
        try
        {
            stored = ShortcutFile.ReadTarget(files.ReadAllBytes(entry.Path));
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Leftovers (startup): {Path} cannot be read ({Kind}); skipped.", path, e.Kind);
            return;
        }

        if (stored is null || Normalize(stored) is not { } target)
        {
            return;
        }

        foreach (var subject in Bound(context, index, target))
        {
            var evidence = new Evidence(EvidenceKind.ShortcutTargetsProgramFile, Confidence.High, subject.Program, path.Value,
                [new(EvidenceDataKeys.ShortcutTarget, target.Value)]);
            result.Add(new Candidate(new FileSystemTarget(path, IsDirectory: false), FindingGroup.Startup, [evidence], [target], entry.Length));
            sources.Add(new(hive, StartupMarkKind.StartupFolder, entry.Name, subject, target, path.Value));
        }
    }

    /// <summary>FR-5: the targets the path binds to (own exe or strictly inside a Full root), when it is no directory/link (nor behind one).
    /// In memory first: the file system is asked only about a path that binds.</summary>
    private List<RemovalTarget> Bound(ScanContext context, ForeignInstallIndex index, NormalizedPath path)
    {
        var bound = context.ScannedTargets.Where(t => ShortcutBinding.Binds(index, t, path)).ToList();
        return bound.Count > 0 && ScanChecks.LinkFree(files, path, log, Area) && ScanChecks.TargetUsable(files, path, log, Area) ? bound : [];
    }

    // ---- StartupApproved (FR-3) ----

    private void ScanMarks(List<Source> sources, List<Candidate> result, CancellationToken ct)
    {
        var containers = new HashSet<RegistryPath>();
        foreach (var hive in Hives)
        {
            foreach (var kind in Enum.GetValues<StartupMarkKind>())
            {
                ct.ThrowIfCancellationRequested();
                var subKey = $@"{StartupLocations.ApprovedContainer}\{kind}";
                if (ScanChecks.Container(registry, normalizer, log, Area, hive, RegistryView.Registry64, subKey, containers) is not { } container)
                {
                    continue;
                }

                foreach (var name in Names(() => registry.GetValueNames(hive, RegistryView.Registry64, subKey), container))
                {
                    ct.ThrowIfCancellationRequested();
                    var paired = sources.Where(s => s.Scope == hive && s.Kind == kind && s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (paired.Count != 1) // none: an orphan; several: ambiguous — skipped (FR-3)
                    {
                        continue;
                    }

                    var source = paired[0];
                    try
                    {
                        if (registry.GetValueBytes(hive, RegistryView.Registry64, subKey, name) is not { } bytes || !StartupLocations.IsMark(bytes))
                        {
                            continue;
                        }

                        var evidence = new Evidence(EvidenceKind.StartupMark, Confidence.High, source.Owner.Program, $@"{container}\{name}",
                        [
                            new(EvidenceDataKeys.Exe, source.Exe.Value), new(EvidenceDataKeys.ValueName, name),
                            new(EvidenceDataKeys.SourceLocation, source.Location), new(EvidenceDataKeys.MarkBytes, StartupLocations.Hex(bytes)),
                        ]);
                        result.Add(new Candidate(new RegistryValueTarget(container, name), FindingGroup.Startup, [evidence], [source.Exe]));
                    }
                    catch (SystemIoException e)
                    {
                        log.LogInformation(e, "Leftovers (startup): mark '{Name}' of {Key} cannot be read ({Kind}); skipped.", name, container, e.Kind);
                    }
                }
            }
        }
    }

    private IReadOnlyList<string> Names(Func<IReadOnlyList<string>> read, RegistryPath container)
    {
        try
        {
            return read();
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Leftovers (startup): {Key} cannot be listed ({Kind}); skipped.", container, e.Kind);
            return [];
        }
    }

    private NormalizedPath? Normalize(string raw)
    {
        var result = normalizer.Normalize(raw, PathInputKind.Literal);
        if (!result.IsSuccess)
        {
            log.LogInformation("Leftovers (startup): '{Path}' is not a path ({Reason}); skipped.", raw, result.Reason);
        }

        return result.Value;
    }

    /// <summary>A found source that a mark can pair with: scope, kind, name, the target it belongs to, its executable and its location.</summary>
    private sealed record Source(RegistryHive Scope, StartupMarkKind Kind, string Name, RemovalTarget Owner, NormalizedPath Exe, string Location);
}
