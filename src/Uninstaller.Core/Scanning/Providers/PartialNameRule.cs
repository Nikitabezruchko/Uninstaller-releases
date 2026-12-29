using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Scanning.Providers;

/// <summary>
/// S-10 (BUG-029-02): a folder or a key found only by a PART of the program name ("Logi" of "Logi Options+") may be shared with other
/// programs ("Logitech G HUB" keeps its data in "Logi\GHUB"). S-06 compares the name of the folder alone and cannot see that. Such
/// a folder is never offered with its contents when a related program is installed (publisher or name), when another program lives
/// inside, or when something inside is named after another program. Doubt means "shared". One instance per scan, not thread-safe.
/// </summary>
internal sealed class PartialNameRule(ForeignInstallIndex index)
{
    private const int MinPrefix = 4; // S-07

    private readonly Dictionary<RemovalTarget, bool> _siblings = [];
    private readonly List<string[]> _foreignWords = [.. index.Foreign.Select(p => Words(p.Name.CleanPublisher).Concat(Words(p.Name.CleanName)).ToArray())];

    /// <param name="name">The name of the folder / key.</param>
    /// <param name="folder">The path of a folder; null for a key.</param>
    /// <param name="children">Names of its direct children; null — they cannot be read.</param>
    public bool MayBeShared(RemovalTarget target, NameAssessment found, string name, NormalizedPath? folder, Func<IEnumerable<string>?> children)
    {
        if (found.Match.Kind != NameMatchKind.Token || (folder is not null && IsOwnRoot(target, folder)) || NamesProgram(target.Anchors.Name, name))
        {
            return false; // S-06 and the walk of the contents still judge every element
        }

        return HasSibling(target)
            || _foreignWords.Any(words => words.Any(w => found.Match.MatchedTokens.Any(t => Related(w, t)))) // "Logi" and "Logitech G HUB"
            || (folder is not null && index.GetProgramsWithRootsBelow(folder).Any(p => p.Target is null))
            || children() is not { } inside
            || inside.Any(child => index.Foreign.Any(p => p.Name.Match(child, NameSubject.Directory).Kind == NameMatchKind.ExactProgramName));
    }

    /// <summary>P-93: a publisher folder / key with nothing named after the program inside may be offered (Low) only when nobody
    /// else can be its owner; any doubt — not at all. "Others" are the foreign programs and the other removal targets (S-05: each
    /// has findings of its own). Not alone when: a foreign program shares a word with the publisher; another program lives in a folder
    /// named after the publisher (wherever it is — so a program without a recorded publisher is seen too, and the key of the publisher
    /// follows its folder); the target's own root there is not fully its own (S-10: a shared folder with neighbours nobody records);
    /// a direct child of any place of the publisher (PublisherPlaces: all its folders and keys) is named exactly as another program; a place cannot be read. The scan and the removal (S-14) ask this.</summary>
    /// <param name="folder">The path of a folder; null for a key.</param>
    /// <param name="children">PublisherPlaces.Children; null — a place cannot be read.</param>
    public bool PublisherIsAlone(RemovalTarget target, NormalizedPath? folder, IEnumerable<string>? children)
    {
        var own = target.Anchors.Name;
        if (own.PublisherCommonness != PublisherCommonness.NotCommon || HasSibling(target) || children is null)
        {
            return false;
        }

        bool InPublisherFolder(NormalizedPath path) =>
            path.Segments.Any(s => own.Match(s, NameSubject.Directory).Kind == NameMatchKind.ExactPublisherName);
        var others = index.Targets.All.Where(t => t != target).ToList();
        var theirs = index.Foreign.SelectMany(p => p.Roots.Concat(p.Executables.Select(e => e.Parent).OfType<NormalizedPath>()))
            .Concat(others.SelectMany(t => index.GetTargetRoots(t).Select(r => r.Root.Path)
                .Concat(index.GetTargetExecutables(t).Select(e => e.Parent).OfType<NormalizedPath>())));
        var names = index.Foreign.Select(p => p.Name).Concat(others.Select(t => t.Anchors.Name)).ToList();
        return !theirs.Any(InPublisherFolder)
            && !index.GetTargetRoots(target).Any(r => r.Trust != RootTrust.Full && InPublisherFolder(r.Root.Path))
            && (folder is null || !index.GetProgramsWithRootsBelow(folder).Any(p => p.Target != target))
            && !children.Any(child => names.Any(n => n.Match(child, NameSubject.Directory).Kind == NameMatchKind.ExactProgramName));
    }

    /// <summary>A root of this target has its own proof (and its own mark when it is a shared folder); so has everything inside a trusted one.</summary>
    private bool IsOwnRoot(RemovalTarget target, NormalizedPath folder) => index.GetTargetRoots(target).Any(r =>
        folder.Equals(r.Root.Path) || (r.Trust == RootTrust.Full && folder.IsDescendantOf(r.Root.Path)));

    /// <summary>The name carries every word of the program name besides the publisher's ones, or the whole name on word boundaries.</summary>
    private static bool NamesProgram(NameProfile program, string name)
    {
        var words = Words(NameProfile.SpellPlus(name));

        // "Logi" is a word of the publisher "Logitech" too: it tells nothing about one program. Short words count: "Logi G" is not "Logi".
        var publisher = Words(program.CleanPublisher);
        var own = Words(program.CleanName).Where(w => !StopWords.Default.Contains(w) && !w.All(char.IsDigit) && !publisher.Any(p => Related(p, w))).ToList();
        return (own.Count > 0 && own.All(w => words.Contains(w, StringComparer.OrdinalIgnoreCase)))
            || (program.ExactName is { } full && CarriesOnBoundaries(words, string.Concat(Words(NameProfile.SpellPlus(full)))));
    }

    /// <summary>Inside a shared folder one word is not enough ("Logi G HUB\Options"): only the whole name of the program.</summary>
    public static bool IsFullName(RemovalTarget target, string name) => target.Anchors.Name.ExactName is { } full
        && CarriesOnBoundaries(Words(NameProfile.SpellPlus(name)), string.Concat(Words(NameProfile.SpellPlus(full))));

    /// <summary>"com.logi.optionsplus.logs" carries "logioptionsplus"; "Logi Goals" does not carry "logigo".</summary>
    private static bool CarriesOnBoundaries(string[] words, string full)
    {
        for (var first = 0; full.Length >= MinPrefix && first < words.Length; first++)
        {
            var joined = string.Empty;
            for (var i = first; i < words.Length && joined.Length < full.Length; i++)
            {
                joined += words[i];
            }

            if (joined.Equals(full, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Another installed program whose publisher or name shares a word with the publisher of the target ("HP Inc." and "HP
    /// Development Company"). Without a publisher the first word of the name stands for it.</summary>
    private bool HasSibling(RemovalTarget target)
    {
        if (!_siblings.TryGetValue(target, out var result))
        {
            var profile = target.Anchors.Name;
            var own = Words(profile.CleanPublisher);
            if (own.Length == 0)
            {
                own = [.. Words(profile.CleanName).Take(1)];
            }

            var telling = own.Where(w => !StopWords.Default.Contains(w)).ToArray();
            own = telling.Length > 0 ? telling : own;
            _siblings[target] = result = _foreignWords.Any(words => words.Any(w => own.Any(o => Related(o, w))));
        }

        return result;
    }

    /// <summary>The same word, or one begins the other ("Logi", "Logitech").</summary>
    private static bool Related(string a, string b) =>
        a.Equals(b, StringComparison.OrdinalIgnoreCase)
        || (Math.Min(a.Length, b.Length) >= MinPrefix && (a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase)));

    private static string[] Words(string text)
    {
        var result = new List<string>();
        foreach (var word in new NameWords(text))
        {
            result.Add(text.Substring(word.Start, word.Length));
        }

        return [.. result];
    }
}
