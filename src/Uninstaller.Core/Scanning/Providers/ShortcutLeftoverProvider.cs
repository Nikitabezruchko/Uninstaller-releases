using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Scanning.Providers;

/// <summary>
/// F-035: shortcuts (.lnk) of the target in the Start menu and on the desktop (current user and all users) and in User Pinned of the
/// current user. A shortcut is proposed only when its STORED target is the program's own exe or a file inside its fully trusted root (FR-2, FR-4) —
/// also when the target is already gone. The finding is the .lnk itself with its size, never the target nor a neighbour (FR-3).
/// The Startup folders are skipped with their content (F-034); links are never entered or read (S-13). Only PROPOSES; read-only. Stateless.
/// </summary>
public sealed class ShortcutLeftoverProvider(
    ISystemEnvironment environment,
    IFileSystem files,
    PathNormalizer normalizer,
    ILogger<ShortcutLeftoverProvider> log) : IFindingProvider
{
    public string Id => "shortcuts";

    public IReadOnlyList<FindingGroup> Groups { get; } = [FindingGroup.Shortcuts];

    public Task<IReadOnlyList<Candidate>> ScanAsync(ScanContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Task.Run(() => Scan(context, ct), ct);
    }

    private IReadOnlyList<Candidate> Scan(ScanContext context, CancellationToken ct)
    {
        if (context.Index is not { } index)
        {
            log.LogInformation("Leftovers (shortcuts): no foreign-install index; nothing is proposed.");
            return [];
        }

        var result = new List<Candidate>();
        var startup = StartupFolders();
        var folders = new HashSet<NormalizedPath>();
        var seen = new HashSet<NormalizedPath>();
        foreach (var root in Roots())
        {
            var pending = new Stack<NormalizedPath>([root]);
            while (pending.TryPop(out var folder))
            {
                ct.ThrowIfCancellationRequested();
                if (startup.Any(folder.IsSameOrDescendantOf) || !folders.Add(folder))
                {
                    continue;
                }

                foreach (var entry in List(folder))
                {
                    ct.ThrowIfCancellationRequested();
                    if (entry.IsReparsePoint
                        || (!entry.IsDirectory && !entry.Name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                        || Normalize(entry.Path) is not { } path)
                    {
                        continue; // a link is never entered nor read (S-13)
                    }

                    if (entry.IsDirectory)
                    {
                        pending.Push(path);
                    }
                    else if (seen.Add(path))
                    {
                        Inspect(entry, path, context, index, result);
                    }
                }
            }
        }

        return result;
    }

    private void Inspect(FileSystemEntry entry, NormalizedPath path, ScanContext context, ForeignInstallIndex index, List<Candidate> result)
    {
        if (entry.Length > ShortcutFile.MaxLength)
        {
            return;
        }

        string? stored;
        try
        {
            stored = ShortcutFile.ReadTarget(files.ReadAllBytes(entry.Path));
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Leftovers (shortcuts): {Path} cannot be read ({Kind}); skipped.", path, e.Kind);
            return;
        }

        if (stored is null || Normalize(stored) is not { } target)
        {
            return;
        }

        // In memory first: the file system is asked about the target only of a shortcut that binds to a target program.
        var bound = context.ScannedTargets.Where(t => ShortcutBinding.Binds(index, t, target)).ToList();
        if (bound.Count == 0 || !TargetUsable(target))
        {
            return;
        }

        foreach (var subject in bound)
        {
            var evidence = new Evidence(EvidenceKind.ShortcutTargetsProgramFile, Confidence.High, subject.Program, path.Value,
                [new(EvidenceDataKeys.ShortcutTarget, target.Value)]);
            result.Add(new Candidate(new FileSystemTarget(path, IsDirectory: false), FindingGroup.Shortcuts, [evidence],
                [target], entry.Length));
        }
    }

    /// <summary>FR-4: the stored target is not a directory and not a link (nor behind one); a missing target is fine — the program
    /// may be uninstalled already. "Cannot tell" rejects.</summary>
    private bool TargetUsable(NormalizedPath target) => ScanChecks.TargetUsable(files, target, log, "shortcuts");

    private IReadOnlyList<FileSystemEntry> List(NormalizedPath folder)
    {
        try
        {
            return files.EnumerateDirectory(folder.Value);
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Leftovers (shortcuts): {Folder} cannot be listed ({Kind}); skipped.", folder, e.Kind);
            return [];
        }
    }

    /// <summary>FR-1: the places of the current user and of all users; each is listed with everything below it.</summary>
    private IEnumerable<NormalizedPath> Roots()
    {
        foreach (var path in new[]
        {
            Known(KnownFolder.StartMenu), Known(KnownFolder.CommonStartMenu), Known(KnownFolder.Desktop), Known(KnownFolder.PublicDesktop),
            Known(KnownFolder.RoamingAppData, @"Microsoft\Internet Explorer\Quick Launch\User Pinned"),
        })
        {
            if (path is { } found)
            {
                yield return found;
            }
        }
    }

    /// <summary>FR-1: both Startup folders (F-034), as known folders and under the Programs of both menus.</summary>
    private ImmutableArray<NormalizedPath> StartupFolders() =>
    [
        .. new[]
        {
            Known(KnownFolder.Startup), Known(KnownFolder.CommonStartup),
            Known(KnownFolder.StartMenuPrograms, "Startup"), Known(KnownFolder.CommonStartMenuPrograms, "Startup"),
        }.OfType<NormalizedPath>(),
    ];

    private NormalizedPath? Known(KnownFolder folder, string? relative = null)
    {
        if (environment.GetKnownFolder(folder) is not { } path)
        {
            log.LogInformation("Leftovers (shortcuts): known folder {Folder} is unknown; it is not searched.", folder);
            return null;
        }

        return Normalize(relative is null ? path : $@"{path.TrimEnd('\\')}\{relative}");
    }

    private NormalizedPath? Normalize(string raw)
    {
        var result = normalizer.Normalize(raw, PathInputKind.Literal);
        if (!result.IsSuccess)
        {
            log.LogInformation("Leftovers (shortcuts): '{Path}' is not a path ({Reason}); skipped.", raw, result.Reason);
        }

        return result.Value;
    }
}
