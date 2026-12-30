using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Scanning.Providers;

namespace Uninstaller.Core.Scanning;

/// <summary>
/// P-96 (F-029 FR-1d): the data folder of %LocalAppData% / %AppData% named exactly as the AppUserModelID of a shortcut to the
/// program's own exe (Tauri, WebView2). The one place of the rules: <see cref="Holds"/> for the search and the re-check before the
/// removal (S-14), <see cref="StillProven"/> for "remove again", which may not be weaker. Read-only.
/// </summary>
internal static class AppUserModelFolder
{
    private const int MaxIdLength = 128;

    // What a quarantine item of such a folder keeps for "remove again": the folder and the program's fully trusted roots.
    private const string FolderKey = "aumidFolder";
    private const string RootsKey = "aumidRoots";
    private const string ExeKey = "aumidExe";
    private const string PublisherKey = "aumidPublisher";

    public sealed record Proof(NormalizedPath Folder, IReadOnlyList<NormalizedPath> Roots, NormalizedPath Exe, string Publisher);

    /// <summary>A plain folder name with dots ("app.zorbix.viewer") which carries a word of the program's own name.</summary>
    public static bool IsOwnId(string id, NameProfile program) =>
        IsId(id) && program.Match(id, NameSubject.Directory) is var match
        && match.MatchedTokens.Any(t => program.ProgramTokens.Contains(t, StringComparer.OrdinalIgnoreCase));

    public static bool IsId(string id) =>
        id.Length is > 2 and <= MaxIdLength && id[0] != '.' && id[^1] != '.' && id.Contains('.', StringComparison.Ordinal)
        && !id.Contains("..", StringComparison.Ordinal) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    /// <summary>
    /// Every shortcut of the Start menu, the desktops, Startup and User Pinned which carries an AppUserModelID, with its stored
    /// target (null - unknown). Complete = false: a place or a shortcut could not be read or understood, so the list proves no
    /// absence. Links are not entered nor read (S-13): a shortcut which is a link (a cloud file) counts as not read; a linked
    /// folder is passed by (Windows keeps such junctions in the Start menu).
    /// </summary>
    public static (IReadOnlyList<(string Id, NormalizedPath? Target)> Shortcuts, bool Complete) ReadShortcuts(
        ISystemEnvironment environment, IFileSystem files, PathNormalizer normalizer, ILogger log,
        Action<SystemIoException>? reportReadFailure = null)
    {
        var result = new List<(string, NormalizedPath?)>();
        var complete = true;
        var pending = new Stack<(string Path, bool Required)>();
        // Required: every Windows has it, so "not found" is a place which cannot be reached (a redirected desktop).
        foreach (var (folder, relative, required) in new (KnownFolder, string?, bool)[]
        {
            (KnownFolder.StartMenu, null, true), (KnownFolder.CommonStartMenu, null, true), (KnownFolder.Desktop, null, true),
            (KnownFolder.PublicDesktop, null, true), (KnownFolder.Startup, null, false), (KnownFolder.CommonStartup, null, false),
            (KnownFolder.RoamingAppData, @"Microsoft\Internet Explorer\Quick Launch\User Pinned", false),
        })
        {
            if (environment.GetKnownFolder(folder) is { Length: > 0 } path)
            {
                pending.Push((relative is null ? path : $@"{path.TrimEnd('\\')}\{relative}", required));
            }
            else
            {
                complete = false;
            }
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (pending.TryPop(out var place))
        {
            var (folder, required) = place;
            if (!seen.Add(folder.TrimEnd('\\')))
            {
                continue;
            }

            IReadOnlyList<FileSystemEntry> entries;
            try
            {
                entries = files.EnumerateDirectory(folder);
            }
            catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
            {
                complete &= !required;
                continue;
            }
            catch (SystemIoException e)
            {
                reportReadFailure?.Invoke(e);
                log.LogInformation(e, "AppUserModelID: '{Folder}' cannot be read ({Kind}).", folder, e.Kind);
                complete = false;
                continue;
            }

            foreach (var entry in entries)
            {
                if (entry.IsDirectory)
                {
                    if (!entry.IsReparsePoint)
                    {
                        pending.Push((entry.Path, false));
                    }

                    continue;
                }

                if (!entry.Name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (entry.IsReparsePoint || entry.Length > ShortcutFile.MaxLength)
                {
                    complete = false;
                    continue;
                }

                try
                {
                    var bytes = files.ReadAllBytes(entry.Path);
                    if (!ShortcutFile.TryReadAppUserModelId(bytes, out var id))
                    {
                        log.LogInformation("AppUserModelID: '{Path}' is not understood.", entry.Path);
                        complete = false;
                    }
                    else if (id is not null)
                    {
                        result.Add((id, ShortcutFile.ReadTarget(bytes) is { } stored
                            ? normalizer.Normalize(stored, PathInputKind.Literal).Value : null));
                    }
                }
                catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
                {
                    // Gone since the listing; the others are still read.
                }
                catch (SystemIoException e)
                {
                    reportReadFailure?.Invoke(e);
                    log.LogInformation(e, "AppUserModelID: '{Path}' cannot be read ({Kind}).", entry.Path, e.Kind);
                    complete = false;
                }
            }
        }

        return (result, complete);
    }

    /// <summary>
    /// The conditions of the proof on the index given (the search, and again before the removal): an own ID, an exe strictly
    /// inside a root which is fully trusted NOW, a folder which may not be shared (S-10) and nobody else who may use it.
    /// </summary>
    public static bool Holds(ForeignInstallIndex index, RemovalTarget target, NormalizedPath exe, NormalizedPath folder,
        PartialNameRule partial, ISystemEnvironment environment, IFileSystem files, PathNormalizer normalizer, ILogger log,
        Action<SystemIoException>? reportReadFailure = null)
    {
        var full = index.GetTargetRoots(target).Where(r => r.Trust == RootTrust.Full).Select(r => r.Root.Path).ToList();
        return IsOwnId(folder.Name, target.Anchors.Name)
            && exe.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            && full.Any(exe.IsDescendantOf)
            && !MayBeShared(partial, target, folder, folder, files, log, reportReadFailure)
            && !IsClaimed(index, target, target.Anchors.Name.ExactName, full, folder, environment, files, normalizer, log, reportReadFailure);
    }

    /// <summary>
    /// "Remove again": the program is gone, so the proof of the removal is read back and every condition is judged on the system as
    /// it is now - any doubt is no. Each folder of the program is absent or holds only what this record restored unchanged
    /// (<paramref name="onlyRestored"/>: a successor or a portable copy is not), and no installed program is in or around it;
    /// the folder itself may not be shared, conflicts with nobody and nobody else claims it.
    /// </summary>
    public static bool StillProven(ForeignInstallIndex index, OwnershipResolver resolver, QuarantineProgram program, Proof proof,
        Func<NormalizedPath, bool> onlyRestored, ISystemEnvironment environment, IFileSystem files, PathNormalizer normalizer, ILogger log)
    {
        if (!proof.Roots.Any(proof.Exe.IsDescendantOf)
            || files.GetQuarantineSource(proof.Folder.Value) is not { IsDirectory: true, IsReparsePoint: false })
        {
            return false;
        }

        var theirs = index.Foreign.SelectMany(p => p.Roots.Concat(p.Executables)).Distinct().ToList();
        if (proof.Roots.Any(root => theirs.Any(t => t.IsSameOrDescendantOf(root) || root.IsSameOrDescendantOf(t))
                // A volume which is away looks like an absent folder: then nothing is proven about the root (S2-1).
                || VolumePolicy.Resolve(environment, root.RootValue) is null
                || (files.GetQuarantineSource(root.Value) is not null && !onlyRestored(root))))
        {
            return false;
        }

        // The target of the record, as far as the record knows it: the rule of S-10 needs its name and publisher.
        var name = NameProfile.Create(program.Name, proof.Publisher.Length == 0 ? null : proof.Publisher, []);
        var target = new RemovalTarget(new ProgramAnchors(new ProgramId(program.ProgramId), program.Name, ProgramTraits.None,
            [], [], [], [], [], [], name, [], []), isAdditional: false);
        return !MayBeShared(new PartialNameRule(index), target, proof.Folder, null, files, log)
            && resolver.FindConflicts(new FileSystemTarget(proof.Folder, IsDirectory: true), Confidence.Medium, []).IsEmpty
            && !IsClaimed(index, null, name.ExactName, proof.Roots, proof.Folder, environment, files, normalizer, log);
    }

    /// <param name="inIndex">The folder, for a target of the index; null - for the target of a record, which the index does not know.</param>
    private static bool MayBeShared(PartialNameRule partial, RemovalTarget target, NormalizedPath folder, NormalizedPath? inIndex,
        IFileSystem files, ILogger log, Action<SystemIoException>? reportReadFailure = null) =>
        target.Anchors.Name.Assess(folder.Name, NameSubject.Directory, isStandardLocation: true) is not { } found
        || partial.MayBeShared(target, found, folder.Name, inIndex, () =>
        {
            try
            {
                return [.. files.EnumerateDirectory(folder.Value).Where(e => e.IsDirectory).Select(e => e.Name)];
            }
            catch (SystemIoException e)
            {
                if (reportReadFailure is not null && e.Kind != IoErrorKind.NotFound)
                {
                    reportReadFailure(e);
                    log.LogInformation(e, "AppUserModelID: '{Folder}' cannot be listed ({Kind}).", folder, e.Kind);
                }

                return null;
            }
        });

    /// <summary>
    /// Somebody else may use <paramref name="folder"/>: another program (installed, or another target) is named as it or as the
    /// program, lives inside it, or has a shortcut with the same ID; a shortcut with the ID points outside
    /// <paramref name="ownRoots"/> or nowhere known; or the shortcuts cannot all be read.
    /// </summary>
    public static bool IsClaimed(ForeignInstallIndex index, RemovalTarget? target, string? fullName,
        IReadOnlyCollection<NormalizedPath> ownRoots, NormalizedPath folder,
        ISystemEnvironment environment, IFileSystem files, PathNormalizer normalizer, ILogger log,
        Action<SystemIoException>? reportReadFailure = null)
    {
        var id = folder.Name;
        // Without a target ("remove again") every installed program is foreign and the only target is a placeholder.
        List<RemovalTarget> others = target is null ? [] : [.. index.Targets.All.Where(t => t != target)];
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { NameWords.Compact(id) };
        if (fullName is not null)
        {
            claimed.Add(NameWords.Compact(fullName));
        }

        bool Named(NameProfile other) => other.ExactNameForms.Any(f => claimed.Contains(NameWords.Compact(f)));
        if (index.Foreign.Any(p => Named(p.Name)) || others.Any(t => Named(t.Anchors.Name))
            || index.Foreign.SelectMany(p => p.Roots).Concat(others.SelectMany(t => t.Anchors.Roots.Select(r => r.Path)))
                .Any(r => r.IsSameOrDescendantOf(folder))
            || index.Foreign.SelectMany(p => p.Executables).Concat(others.SelectMany(t => t.Anchors.Executables))
                .Any(e => e.IsDescendantOf(folder))
            // The shortcut of another target may be gone already: what was seen before the uninstall counts too.
            || others.SelectMany(t => t.Anchors.Extra).Select(AppUserModelShortcut.TryParse)
                .Any(s => s is not null && s.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var (shortcuts, complete) = ReadShortcuts(environment, files, normalizer, log, reportReadFailure);
        return !complete || shortcuts.Any(s => s.Id.Equals(id, StringComparison.OrdinalIgnoreCase)
            && (s.Target is not { } exe || !ownRoots.Any(exe.IsDescendantOf)));
    }

    /// <summary>The data of a quarantine item of the folder.</summary>
    public static Dictionary<string, string> Mark(Proof proof) => new(StringComparer.Ordinal)
    {
        [FolderKey] = proof.Folder.Value,
        [RootsKey] = string.Join('|', proof.Roots.Select(r => r.Value)),
        [ExeKey] = proof.Exe.Value,
        [PublisherKey] = proof.Publisher,
    };

    public static bool HasMark(IReadOnlyDictionary<string, string> data) => data.ContainsKey(FolderKey);

    public static IReadOnlyDictionary<string, string>? MarkOf(IReadOnlyDictionary<string, string> data) =>
        HasMark(data)
            ? data.Where(p => p.Key is FolderKey or RootsKey or ExeKey or PublisherKey).ToDictionary(StringComparer.Ordinal)
            : null;

    /// <summary>The mark read back: null when it does not hold for <paramref name="path"/> - the folder must be a direct child of
    /// %LocalAppData% or %AppData% with an own ID of the program, and the path the folder or inside it.</summary>
    public static Proof? Marked(IReadOnlyDictionary<string, string> data,
        NormalizedPath path, NameProfile program, ISystemEnvironment environment, PathNormalizer normalizer)
    {
        if (!data.TryGetValue(FolderKey, out var stored) || !data.TryGetValue(RootsKey, out var roots)
            || !data.TryGetValue(ExeKey, out var exeText) || !data.TryGetValue(PublisherKey, out var publisher)
            || PathNormalizer.RestorePath(exeText) is not { } exe
            || PathNormalizer.RestorePath(stored) is not { } folder || !path.IsSameOrDescendantOf(folder)
            || !IsOwnId(folder.Name, program)
            || !new[] { KnownFolder.LocalAppData, KnownFolder.RoamingAppData }.Any(k =>
                environment.GetKnownFolder(k) is { Length: > 0 } known
                && normalizer.Normalize(known.TrimEnd('\\'), PathInputKind.Literal).Value == folder.Parent))
        {
            return null;
        }

        return new(folder, [.. roots.Split('|', StringSplitOptions.RemoveEmptyEntries)
            .Select(PathNormalizer.RestorePath).OfType<NormalizedPath>()], exe, publisher);
    }
}
