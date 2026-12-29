using System.Collections.Immutable;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Scanning;

/// <summary>
/// F-057: the install folders of the primary target and whether anything foreign is at them. One definition for the removal without a
/// selection (FR-8) and for the S-06 exceptions of FR-15 and FR-16, so they cannot drift apart. Pure.
/// </summary>
internal static class OwnInstallFolders
{
    /// <summary>FR-8, FR-15, FR-16: a namesake without a known root could be installed in the target folder.</summary>
    public static bool IsUnplacedNamesake(ForeignInstallIndex index, IndexedProgram other)
    {
        if (!other.InstallRoots.IsEmpty)
        {
            return false;
        }

        var own = index.Targets.Primary.Anchors;
        return NameWords.Compact(other.DisplayName).Equals(NameWords.Compact(own.DisplayName), StringComparison.OrdinalIgnoreCase)
            || (own.Name.ExactName is { } name && other.Name.ExactName is { } theirs
                && NameWords.Compact(name).Equals(NameWords.Compact(theirs), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The InstallLocation folders of the program itself (the components of MSI are among them); without any install root — the
    /// folders of its exe. Never a folder of a related record.</summary>
    public static IEnumerable<NormalizedPath> Of(ProgramAnchors anchors)
    {
        var source = anchors.Roots.Any(AnchorService.IsInstallRoot) ? AnchorRootSource.InstallLocation : AnchorRootSource.ExecutableFolder;
        return anchors.OwnRoots.Where(r => r.Source == source).Select(r => r.Path);
    }

    /// <summary>Foreign programs with a root inside the folder, or among its deepest owners. A root above the folder of the program is
    /// not among them.</summary>
    public static List<IndexedProgram> ForeignAt(ForeignInstallIndex index, NormalizedPath folder) =>
        [.. index.GetProgramsWithRootsBelow(folder).Concat(index.GetOwners(folder).Programs).Where(p => p.Target is null)];

    /// <summary>Other programs whose folder is above the folder of the program. The roots of launchers and of their libraries do not
    /// count: a game with an uninstaller of its own lies in one. The folders of a package manager (F-091) do count.</summary>
    public static IEnumerable<IndexedProgram> ForeignAbove(ForeignInstallIndex index, NormalizedPath folder) =>
        RootsAround(index, folder.Parent).SelectMany(o => o.Programs).Where(p => p.Target is null && !p.HoldsGames);

    /// <summary>Every root that contains the path (or is it), the deepest first.</summary>
    public static IEnumerable<PathOwners> RootsAround(ForeignInstallIndex index, NormalizedPath? path)
    {
        while (path is not null)
        {
            var owners = index.GetOwners(path);
            if (owners.Root is not { } root)
            {
                yield break;
            }

            yield return owners;
            path = root.Parent;
        }
    }

    /// <summary>S-06 (P-110): the own install folders which are certainly the primary target's alone — full trust (never a shared
    /// folder), no foreign root or exe inside, at or above.</summary>
    public static ImmutableArray<NormalizedPath> Exclusive(ForeignInstallIndex index)
    {
        var primary = index.Targets.Primary;
        var trusted = index.GetTargetRoots(primary).Where(r => r.Trust == RootTrust.Full).Select(r => r.Root.Path).ToHashSet();
        return [.. Of(primary.Anchors).Where(p => trusted.Contains(p) && ForeignAt(index, p).Count == 0 && !ForeignAbove(index, p).Any()
            && !index.Foreign.Any(f => f.Executables.Any(exe => exe.IsDescendantOf(p))))];
    }
}
