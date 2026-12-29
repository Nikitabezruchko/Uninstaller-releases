using Uninstaller.Core.Findings;
using Uninstaller.Core.Scanning.Contents;

namespace Uninstaller.Core.Removal;

/// <summary>
/// BUG-049-02: which subfolders of one element-wise folder are tried as one move. A candidate has nothing inside it that stays or is
/// handled on its own, and is not too big to be checked at one go. Only a choice of what to try: whether it may go whole is decided
/// by <see cref="RemovalContent.InspectSubtree"/> at that moment.
/// </summary>
internal sealed class WholeSubfolders
{
    /// <summary>A bigger folder is split into its subfolders, and what lies directly in it goes one by one: the time between the
    /// check of an element and the move stays bounded, the progress moves and "Stop" loses little of the checking.</summary>
    internal const int Limit = 2000;

    private readonly Dictionary<FindingTarget, List<FindingTarget>> _inside = [];
    private readonly HashSet<FindingTarget> _excluded = [];
    private readonly HashSet<FindingTarget> _failedMoves = [];
    private readonly HashSet<FindingTarget> _oneByOne = [];
    private readonly HashSet<FindingTarget> _diverged = [];
    private readonly HashSet<FindingTarget> _planned;
    private readonly FileSystemTarget _root;

    private WholeSubfolders(FileSystemTarget root, IReadOnlyList<FindingTarget> eligible, IEnumerable<FindingTarget> staying)
    {
        _root = root;
        _planned = [.. eligible];
        foreach (var target in eligible)
        {
            foreach (var folder in FoldersAbove(target))
            {
                if (!_inside.TryGetValue(folder, out var list))
                {
                    _inside[folder] = list = [];
                }

                list.Add(target);
            }
        }

        Refused(staying);
    }

    /// <summary>Null for every finding which is not a folder removed element by element.</summary>
    public static WholeSubfolders? Of(Finding finding, IReadOnlyList<FindingTarget> eligible, IEnumerable<FindingTarget> staying) =>
        finding is { Target: FileSystemTarget { IsDirectory: true } root, Contents.Mode: ContentMode.ElementWise }
            ? new(root, eligible, staying) : null;

    public IReadOnlySet<FindingTarget> Planned => _planned;

    /// <summary>The planned elements inside the folder, at any depth.</summary>
    public IReadOnlyList<FindingTarget> Inside(FileSystemTarget folder) =>
        _inside.TryGetValue(folder, out var list) ? list : [];

    /// <summary>The folder and every planned element inside it.</summary>
    public IReadOnlyList<FindingTarget> Elements(FileSystemTarget folder) => [folder, .. Inside(folder)];

    /// <summary>These stay or go on their own: no folder above them (and not they themselves) goes whole.</summary>
    public void Refused(IEnumerable<FindingTarget> targets)
    {
        foreach (var target in targets)
        {
            _excluded.Add(target);
            _excluded.UnionWith(FoldersAbove(target));
        }
    }

    /// <summary>A folder which was tried did not pass its checks.</summary>
    public void CheckRefused(FileSystemTarget folder, IEnumerable<FindingTarget> refused)
    {
        _diverged.Add(folder);
        Refused(refused);
    }

    /// <summary>S-14 (P-108): after a check or a move of a folder did not hold, nothing inside it is checked with reused lists.</summary>
    public bool ReadsAfresh(FileSystemTarget folder) => RemovalContent.InsideAny(folder, _diverged);

    /// <summary>The move of a checked folder did not happen (something in use or changed): its direct subfolders are tried once;
    /// inside one of those which fails too everything goes element by element.</summary>
    public void MoveFailed(FileSystemTarget folder)
    {
        _excluded.Add(folder);
        _diverged.Add(folder);
        if (FoldersAbove(folder).Any(_failedMoves.Contains))
        {
            _oneByOne.Add(folder);
        }

        _failedMoves.Add(folder);
    }

    /// <summary>The top-most folder to try now which holds <paramref name="element"/> (or is it); null - the element goes alone.</summary>
    public FileSystemTarget? Next(FindingTarget element) => FoldersAbove(element).Reverse()
        .Concat(element is FileSystemTarget { IsDirectory: true } self ? [self] : [])
        .FirstOrDefault(f => _planned.Contains(f) && !_excluded.Contains(f) && !RemovalContent.InsideAny(f, _oneByOne)
            && Inside(f).Count is > 0 and <= Limit);

    /// <summary>The folders between the element and the folder of the finding, the nearest first.</summary>
    private IEnumerable<FileSystemTarget> FoldersAbove(FindingTarget target)
    {
        if (target is not FileSystemTarget file)
        {
            yield break;
        }

        for (var path = file.Path.Parent; path is not null && path.IsDescendantOf(_root.Path); path = path.Parent)
        {
            yield return new FileSystemTarget(path, IsDirectory: true);
        }
    }
}
