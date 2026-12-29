using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Safety;

namespace Uninstaller.Core.Scanning.Contents;

/// <summary>What keeps a folder of %TEMP% from going whole (path → rule; empty = nothing), the size of its files and the number
/// of elements inside.</summary>
internal sealed record TempCheck(IReadOnlyDictionary<NormalizedPath, string> Kept, long Size, int Elements = 0)
{
    public bool IsClean => Kept.Count == 0;
}

/// <summary>
/// BUG-049-03 (user's decision, 2026-12-29; the narrow exception of S-10/S-06/S-14): a ticked folder strictly inside the %TEMP% of
/// the current user goes to quarantine as one move, like in Explorer, whatever its confidence; names inside are not matched against
/// other programs. What still keeps it: a root or an exe of another program, a shared file (S-09), the quarantine marker, a system
/// link, a folder which cannot be listed. Findings inside are the caller's business; protected places above are the guard's.
/// One check for the search and for the look before the move: the registries are asked about the few paths which lie inside, the
/// folder itself is only listed - nothing is asked per element. Read-only.
/// </summary>
internal static class TempFolder
{
    /// <summary>A folder finding which the user ticks himself (not ticked by default), is not game saves itself (S-11), covers its
    /// contents (never a shared folder) and lies strictly inside %TEMP%.</summary>
    public static bool Applies(Finding finding, ISystemEnvironment environment, PathNormalizer normalizer) =>
        finding is { Target: FileSystemTarget { IsDirectory: true } folder, SkipReason: null, IsSelectedByDefault: false, Group: not FindingGroup.Saves }
        && PlanBuilder.Covers(finding)
        && Root(environment, normalizer) is { } temp && folder.Path.IsDescendantOf(temp);

    /// <summary>%TEMP% is a variable anyone may set, and without it Windows gives the profile: only a folder that is evidently a
    /// temporary one counts, which is no protected folder, holds none and lies in no other profile.</summary>
    private static NormalizedPath? Root(ISystemEnvironment environment, PathNormalizer normalizer)
    {
        NormalizedPath? Known(KnownFolder folder, string tail = "") => environment.GetKnownFolder(folder) is { } raw
            ? normalizer.Normalize(raw.TrimEnd('\\') + tail, PathInputKind.Literal).Value : null;

        if (Known(KnownFolder.UserTemp) is not { IsVolumeRoot: false } temp)
        {
            return null;
        }

        if (!temp.Name.Equals("Temp", StringComparison.OrdinalIgnoreCase) && !temp.Name.Equals("Tmp", StringComparison.OrdinalIgnoreCase)
            && !(Known(KnownFolder.LocalAppData, @"\Temp") is { } usual && temp.IsSameOrDescendantOf(usual)))
        {
            return null;
        }

        var users = Known(KnownFolder.UserProfiles);
        var inProfiles = (users is not null && temp.IsDescendantOf(users))
            || (temp.Segments.Count > 1 && temp.Segments[0].Equals("Users", StringComparison.OrdinalIgnoreCase));
        if (inProfiles && !(Known(KnownFolder.UserProfile) is { } profile && temp.IsDescendantOf(profile)))
        {
            return null;
        }

        return ProtectedPathSet.Build(environment, normalizer, IsNotTemp).Match(temp) is null ? temp : null;
    }

    /// <summary>The rows of S-03 which say something about %TEMP% as a root: not its own ones, and not the folder of the application
    /// (run from inside Temp it is kept by the check of the folder around it).</summary>
    private static bool IsNotTemp(ProtectedLocation location) => location.Base is not (KnownFolder.UserTemp or KnownFolder.ApplicationDirectory)
        && !(location.Relative?.EndsWith("Temp", StringComparison.OrdinalIgnoreCase) ?? false);

    /// <param name="list">The listing of the search or of the quarantine source.</param>
    /// <exception cref="OperationCanceledException">"Stop".</exception>
    public static TempCheck Check(NormalizedPath folder, RemovalTarget owner, ForeignInstallIndex index, ISafetyGuard guard,
        SafetyContext context, bool isRecheck, PathNormalizer normalizer, IRegistry registry, IFileSystem files,
        Func<string, IReadOnlyList<FileSystemEntry>> list, ILogger log, CancellationToken ct)
    {
        var kept = new Dictionary<NormalizedPath, string>();

        // Installed programs, from their side: the few paths they own, not every element of the folder.
        if (index.GetOwners(folder).Programs.Any(p => p.Target != owner))
        {
            kept[folder] = "S-05";
        }

        foreach (var program in index.GetProgramsWithRootsBelow(folder).Where(p => p.Target != owner))
        {
            foreach (var root in program.Roots.Where(r => r.IsDescendantOf(folder)))
            {
                kept[root] = "S-05";
            }
        }

        var executables = index.Foreign.SelectMany(p => p.Executables)
            .Concat(index.Targets.All.Where(t => t != owner).SelectMany(t => t.Anchors.Executables));
        foreach (var exe in executables.Where(e => e.IsDescendantOf(folder)))
        {
            kept[exe] = "S-05";
        }

        try
        {
            var shared = context.GetSharedFileData(() => SharedFileData.Build(registry, normalizer, log));
            foreach (var file in shared.SharedDlls.Keys.Concat(shared.MsiClients.Keys).Where(f => f.IsDescendantOf(folder)))
            {
                ct.ThrowIfCancellationRequested();
                if (guard.FindSharedUse(file, context, isRecheck) is not null && files.GetQuarantineSource(file.Value) is not null)
                {
                    kept[file] = "S-09";
                }
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogWarning(e, "The shared files cannot be read; {Folder} does not go whole.", folder);
            kept[folder] = "S-09";
        }

        return kept.Count > 0 ? new(kept, 0) : Walk(folder, normalizer, list, kept, log, ct);
    }

    private static TempCheck Walk(NormalizedPath folder, PathNormalizer normalizer, Func<string, IReadOnlyList<FileSystemEntry>> list,
        Dictionary<NormalizedPath, string> kept, ILogger log, CancellationToken ct)
    {
        long size = 0;
        var elements = 0;
        var pending = new Stack<string>();
        pending.Push(folder.Value);
        while (pending.TryPop(out var current))
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<FileSystemEntry> children;
            try
            {
                children = list(current);
            }
            catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound && current != folder.Value)
            {
                continue; // a temporary folder which is gone meanwhile
            }
            catch (SystemIoException e)
            {
                log.LogInformation(e, "{Folder} cannot be listed; {Root} does not go whole.", current, folder);
                Keep(current, "S-13");
                continue;
            }

            foreach (var child in children)
            {
                ct.ThrowIfCancellationRequested();
                elements++;
                if (child.Path.EndsWith(@"\" + QuarantineMarker.FileName, StringComparison.OrdinalIgnoreCase)
                    || (child.IsReparsePoint && child.Attributes.HasFlag(FileAttributes.System)))
                {
                    Keep(child.Path, "S-03");
                }
                else if (!child.IsReparsePoint) // a link goes itself, its target is never looked at (S-13)
                {
                    if (child.IsDirectory)
                    {
                        pending.Push(child.Path);
                    }
                    else
                    {
                        size += child.Length;
                    }
                }
            }
        }

        return new(kept, size, elements);

        void Keep(string path, string rule) =>
            kept[normalizer.Normalize(path, PathInputKind.Literal) is { IsSuccess: true } found ? found.Value : folder] = rule;
    }
}
