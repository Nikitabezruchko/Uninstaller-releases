using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Anchors;

/// <summary>
/// F-036 FR-3a through the F-027 FR-14 extension: BEFORE the uninstall remembers every Classes extension (HKCU and HKLM) whose ProgID in
/// the same container starts a file strictly inside the program's own folder — the native uninstaller usually removes the ProgID and
/// leaves the extension pointing at nothing. A command that also names other paths, a link or any failed read — not remembered.
/// Classes is read once per catalog snapshot, however many targets there are. Never adds roots. Read-only, synchronous, thread-safe.
/// </summary>
public sealed class AssociationAnchorContributor(
    IRegistry registry,
    IFileSystem fileSystem,
    PathNormalizer normalizer,
    ILogger<AssociationAnchorContributor> log) : IAnchorContributor
{
    private const RegistryView View = RegistryView.Registry64;

    private readonly TrustedInstallRoots _roots = new(fileSystem, normalizer);
    private readonly ConditionalWeakTable<CatalogSnapshot, Lazy<List<Read>>> _read = [];

    public string Id => "associations";

    public TargetContribution ContributeToTarget(InstalledProgram program, CatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(snapshot);
        var roots = _roots.RootsAndIconFolders(program, snapshot);
        if (roots.Count == 0)
        {
            return TargetContribution.None;
        }

        var anchors = _read.GetValue(snapshot, _ => new(ReadAll)).Value
            .Where(c => roots.Any(c.Exe.IsDescendantOf) && IsFile(c.Exe))
            .Select(c => new AssociationChain(c.Hive, c.Container, c.Extension, c.ProgId, c.Exe.Value).ToAnchor())
            .ToList();
        return anchors.Count == 0 ? TargetContribution.None : new TargetContribution(anchors, []);
    }

    public IReadOnlyList<ForeignRootContribution> ContributeForeignRoots(CatalogSnapshot snapshot) => [];

    private List<Read> ReadAll()
    {
        var result = new List<Read>();
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            var containers = AssociationLocations.Containers(hive);
            for (var i = 0; i < containers.Length; i++)
            {
                foreach (var extension in Extensions(hive, containers[i]))
                {
                    if (Chain(hive, containers[i], extension) is var (progId, exe))
                    {
                        result.Add(new(hive, i, extension, progId, exe));
                    }
                }
            }
        }

        return result;
    }

    private IEnumerable<string> Extensions(RegistryHive hive, string container)
    {
        try
        {
            return registry.GetSubKeyNames(hive, View, container).Where(n => n.StartsWith('.')).ToList();
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Associations: {Container} cannot be listed ({Kind}).", container, e.Kind);
            return [];
        }
    }

    private (string ProgId, NormalizedPath Exe)? Chain(RegistryHive hive, string container, string extension)
    {
        try
        {
            if (registry.GetValue(hive, View, $@"{container}\{extension}", string.Empty) is not RegistryStringValue { Value: { } text }
                || text.Trim() is var progId && !AssociationLocations.IsProgIdName(progId))
            {
                return null;
            }

            var key = $@"{container}\{progId}";
            var command = $@"{key}\shell\open\command";
            if (registry.GetKeyInfo(hive, View, key) is not { IsLink: false } || registry.GetKeyInfo(hive, View, command) is not { IsLink: false })
            {
                return null;
            }

            var raw = registry.GetValue(hive, View, command, string.Empty);
            return StartupLocations.ParseCommand(raw, normalizer, fileSystem)?.Exe is { } exe
                && !StartupLocations.ArgumentPathsOf(raw, normalizer, fileSystem).Any()
                    ? (progId, exe)
                    : null;
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Associations: the chain of '{Extension}' cannot be read ({Kind}).", extension, e.Kind);
            return null;
        }
    }

    private bool IsFile(NormalizedPath exe)
    {
        try
        {
            return fileSystem.GetEntry(exe.Value) is { IsDirectory: false, IsReparsePoint: false };
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Associations: {Path} cannot be examined ({Kind}).", exe, e.Kind);
            return false;
        }
    }

    private sealed record Read(RegistryHive Hive, int Container, string Extension, string ProgId, NormalizedPath Exe);
}
