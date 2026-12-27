using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.Core.Shell;

public enum FileOwnerRefusal
{
    NotFound,
    Ambiguous,
    SystemComponent,
    ProtectedPath,
    BrokenShortcut,
    ListUnavailable,
}

/// <summary>Exactly one of the two is set.</summary>
public sealed record FileOwner(InstalledProgram? Program, FileOwnerRefusal? Refusal);

/// <summary>F-078 FR-4: the program that owns an exe or the target of a shortcut. Reads only; the file is never started.</summary>
public sealed class ProgramByFileResolver(
    ICatalogRefresh catalog,
    IAnchorService anchors,
    PathNormalizer normalizer,
    ISystemEnvironment environment,
    IFileSystem files,
    ILogger<ProgramByFileResolver> log)
{
    /// <param name="path">Already passed <see cref="OpenRequest.IsValidSyntax"/>.</param>
    public Task<FileOwner> ResolveAsync(string path, CancellationToken ct) => Task.Run(() => ResolveCoreAsync(path, ct), ct);

    private async Task<FileOwner> ResolveCoreAsync(string path, CancellationToken ct)
    {
        try
        {
            // Fail-closed, as before a removal: an unread record could be the real (deeper) owner of the file.
            var snapshot = await catalog.RefreshAsync(ct).ConfigureAwait(false);

            var target = path;
            if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                if (ShortcutTarget(path) is not { } found)
                {
                    return Refused(FileOwnerRefusal.BrokenShortcut);
                }

                target = found;
            }

            if (normalizer.Normalize(target, PathInputKind.Literal).Value is not { } exe)
            {
                return Refused(FileOwnerRefusal.NotFound);
            }

            var protectedPaths = ProtectedPathSet.Build(environment, normalizer);
            if (protectedPaths.MissingRequired is not null || protectedPaths.Match(exe) is not null)
            {
                return Refused(FileOwnerRefusal.ProtectedPath);
            }

            var index = await anchors.BuildForeignOnlyIndexAsync(snapshot, ct).ConfigureAwait(false);
            return Choose(snapshot, index, exe);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            log.LogError(e, "Explorer menu: the owner of the file could not be determined.");
            return Refused(FileOwnerRefusal.ListUnavailable);
        }
    }

    private static FileOwner Choose(CatalogSnapshot snapshot, ForeignInstallIndex index, NormalizedPath exe)
    {
        // The index protects generously (folders of uninstallers and icons are roots too); ownership needs a proof: the deepest
        // INSTALLATION folder containing the file, or a record naming exactly this exe. Two different programs — no choice.
        var folders = index.Foreign
            .SelectMany(p => p.InstallRoots.Where(exe.IsDescendantOf).Select(root => (Program: p, Depth: root.Segments.Count)))
            .ToList();
        var depth = folders.Count == 0 ? 0 : folders.Max(f => f.Depth);
        var deepest = folders.Where(f => f.Depth == depth).Select(f => f.Program).ToList();
        List<InstalledProgram> owners = [.. Programs(snapshot, deepest)
            .Union(Programs(snapshot, index.Foreign.Where(p => p.OwnExecutables.Contains(exe))))];
        if (owners.Count > 0 && deepest.Any(p => snapshot.Find(p.Id) is not { } program || program.Data.InstallerType == InstallerType.Store))
        {
            return Refused(FileOwnerRefusal.Ambiguous); // the folder is also a Store package: no choice between them
        }

        return owners.Count switch
        {
            0 => Refused(FileOwnerRefusal.NotFound),
            > 1 => Refused(FileOwnerRefusal.Ambiguous),
            _ => ForcedUninstallGuard.IsOffered(owners[0]) ? new FileOwner(owners[0], null) : Refused(FileOwnerRefusal.SystemComponent),
        };
    }

    // Records outside the catalog (Store packages), folders of libraries (RootsHolder) and Store apps own nothing here.
    private static List<InstalledProgram> Programs(CatalogSnapshot snapshot, IEnumerable<IndexedProgram> indexed) =>
        [.. indexed.Select(p => snapshot.Find(p.Id))
            .OfType<InstalledProgram>()
            .Where(p => p.Data.LauncherRole != LauncherRole.RootsHolder && p.Data.InstallerType != InstallerType.Store)
            .Distinct()];

    private string? ShortcutTarget(string path)
    {
        try
        {
            if (files.GetEntry(path) is not { IsDirectory: false } entry || entry.Length > ShortcutFile.MaxLength
                || ShortcutFile.ReadTarget(files.ReadAllBytes(path)) is not { } target
                || !OpenRequest.IsValidSyntax(target) || !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                || environment.GetVolumeForPath(target) is not { Kind: not VolumeKind.Network }
                || files.GetEntry(target) is not { IsDirectory: false })
            {
                return null;
            }

            return target;
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Explorer menu: the shortcut could not be read.");
            return null;
        }
    }

    private static FileOwner Refused(FileOwnerRefusal refusal) => new(null, refusal);
}
