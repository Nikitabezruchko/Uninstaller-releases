using System.Collections.Immutable;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Scanning.Contents;

namespace Uninstaller.Core.Scanning;

/// <summary>
/// S-06 (BUG-036-06, user's decision): inside a folder which is confidently the removed program's own — named exactly after it, or its
/// profile folder (.config, ~\.name) — ONE shared word does not give a file or a folder to another program ("node.exe" and "Node.js").
/// Only file-system contents and only <see cref="EvidenceKind.NameToken"/> conflicts: exact program and publisher names (common ones
/// too), paths, exe, codes, foreign roots and the SafetyGuard are not affected. A name carrying all the words of a longer program name
/// stays. Used by the search (contents walk) and by the re-check before the removal, so they cannot drift apart.
/// </summary>
internal static class OwnedFolderContent
{
    /// <summary>True: <paramref name="conflicts"/> of <paramref name="element"/> do not count.</summary>
    public static bool Exempts(FindingLookup findings, RemovalTarget owner, FindingTarget element, ImmutableArray<ConflictingProgram> conflicts)
    {
        // A finding is judged by its own evidence (the search does not relax it either): only the contents of a folder are.
        if (element is not FileSystemTarget file || findings.Find(element) is not null
            || !conflicts.All(c => c.Evidence.All(e => e.Kind == EvidenceKind.NameToken) && !CarriesFullName(file.Path.Name, c.DisplayName)))
        {
            return false;
        }

        for (var folder = file.Path.Parent; folder is not null; folder = folder.Parent)
        {
            if (findings.Find(new FileSystemTarget(folder, IsDirectory: true)) is not { } holder)
            {
                continue;
            }

            // Saves (S-11), skipped folders and the findings of another program are never relaxed, whatever is above them.
            if (holder.SkipReason is not null || holder.Group == FindingGroup.Saves || !ReferenceEquals(holder.Owner, owner))
            {
                return false;
            }

            if (IsOwnFolder(holder))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsOwnFolder(Finding holder) =>
        holder.Target is FileSystemTarget { IsDirectory: true }
        && PlanBuilder.Covers(holder) // never a folder shared by many programs
        && holder.Evidence.Any(e => e.CoversContents && e.Program == holder.Owner.Program
            && (e.Kind == EvidenceKind.UserConfigFolder
                || (e.Kind == EvidenceKind.AppUserModelIdFolder && e.Confidence >= Confidence.Medium)
                || (e.Kind == EvidenceKind.ExactProgramName && e.Confidence >= Confidence.Medium)));

    /// <summary>All words of a name of two or more words, short ones too ("Node.js" is not "node_modules"); of three or more words the
    /// first may be missing, it is usually the publisher ("visual studio code.json" and "Microsoft Visual Studio Code").</summary>
    internal static bool CarriesFullName(string element, string program)
    {
        var words = Words(NameCleaner.CleanProgramName(program));
        if (words.Count < 2)
        {
            return false; // a one-word name is protected by the exact match only
        }

        var own = Words(element).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return words.Skip(words.Count > 2 ? 1 : 0).All(own.Contains);
    }

    private static List<string> Words(string text)
    {
        var result = new List<string>();
        foreach (var word in new NameWords(text))
        {
            result.Add(text.Substring(word.Start, word.Length));
        }

        return result;
    }
}
