using System.Collections.Immutable;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Scanning;

/// <summary>
/// S-06 (F-082 FR-1, FR-2): the evidence in favour of every program OUTSIDE the scanned targets — the foreign programs of the index
/// and the additional targets excluded by S-15 (P-11 safety O-4) — and the resulting conflicts. Reverse dictionaries are built once
/// (exact name forms, non-common publisher forms, tokens, ProductCodes/PFNs, exe), so one query never scans every program (NFR-1).
/// Pure, read-only, thread-safe after construction.
/// </summary>
internal sealed class OwnershipResolver
{
    private const int MinTokenLength = 4;

    private readonly ForeignInstallIndex _index;
    private readonly Dictionary<IndexedProgram, Subject> _foreign = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<RemovalTarget, Subject> _excludedTargets = [];
    private readonly Dictionary<string, List<Subject>> _exactNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<Subject>> _publishers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<Subject>> _tokens = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<(Subject Subject, EvidenceKind Kind)>> _codes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<NormalizedPath, List<Subject>> _executables = [];

    public OwnershipResolver(ForeignInstallIndex index, IReadOnlyCollection<RemovalTarget> excludedTargets)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(excludedTargets);
        _index = index;
        var order = 0;
        foreach (var program in index.Foreign)
        {
            var subject = new Subject(order++, program.Id, program.DisplayName, program.Name);
            _foreign[program] = subject;
            Register(subject, program.ProductCodes, program.PackageFamilyNames, program.Executables);
        }

        foreach (var target in excludedTargets)
        {
            var anchors = target.Anchors;
            var subject = new Subject(order++, anchors.Program, anchors.DisplayName, anchors.Name);
            _excludedTargets[target] = subject;
            Register(subject, anchors.ProductCodes, anchors.PackageFamilyNames, anchors.Executables);
        }
    }

    /// <summary>FR-1/FR-2. Empty — no conflict. <paramref name="confidence"/> — of the finding (or inherited, for contents).
    /// <paramref name="proof"/> — the evidence of the finding whose OWN target this is (never for its contents).</summary>
    public ImmutableArray<ConflictingProgram> FindConflicts(FindingTarget target, Confidence confidence, IReadOnlyList<NormalizedPath> referencedPaths,
        IReadOnlyList<Evidence>? proof = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(referencedPaths);
        var found = new Dictionary<Subject, List<Evidence>>();
        var (name, kind) = NameOf(target);
        var source = FindingAssembler.Describe(target);

        // High: the same root (or inside it), a value pointing into its root or at its exe, the name is its ProductCode/PFN.
        if (target is FileSystemTarget file)
        {
            AddOwners(file.Path, source, found);
        }

        foreach (var path in referencedPaths)
        {
            AddOwners(path, path.Value, found);
            if (_executables.TryGetValue(path, out var owners))
            {
                foreach (var subject in owners)
                {
                    Add(found, subject, new Evidence(EvidenceKind.ValueReferencesProgramExe, Confidence.High, subject.Id, source, [new(EvidenceDataKeys.Exe, path.Value)]));
                }
            }
        }

        if (name.Length > 0 && _codes.TryGetValue(name, out var coded))
        {
            foreach (var (subject, codeKind) in coded)
            {
                var key = codeKind == EvidenceKind.MsiProductCode ? EvidenceDataKeys.ProductCode : EvidenceDataKeys.PackageFamilyName;
                Add(found, subject, new Evidence(codeKind, Confidence.High, subject.Id, source, [new(key, name)]));
            }
        }

        // Medium/Low: candidates from the dictionaries, confirmed by the F-010 table of the subject itself.
        foreach (var subject in NameCandidates(name, kind))
        {
            if (subject.Name.Assess(name, kind, isStandardLocation: true) is not { } assessment)
            {
                continue;
            }

            var data = assessment.EvidenceKind == EvidenceKind.NameToken
                ? new KeyValuePair<string, string>(EvidenceDataKeys.Tokens, string.Join(';', assessment.Match.MatchedTokens))
                : new KeyValuePair<string, string>(EvidenceDataKeys.Name, name);
            Add(found, subject, new Evidence(assessment.EvidenceKind, assessment.Confidence, subject.Id, source, [data]));
        }

        // S-06: a game removed by its launcher has the launcher's word in its name ("zorbix-steam-edition"). A folder that carries
        // the whole name of the game is not taken away by that one word alone, provided the name has a word of the game itself
        // besides it; any other word, path, exe or code still conflicts.
        // In a batch (F-076) every program the user chose counts, each with its own launcher words only.
        var named = _index.Targets.All.Where(t => !t.IsAdditional && t.Anchors.LauncherWords.Length > 0
            && t.Anchors.Name.ProgramTokens.Count > 0 && t.Anchors.Name.ExactName is { } exact
            && NameWords.Compact(name).Equals(NameWords.Compact(exact), StringComparison.OrdinalIgnoreCase)).ToList(); // "game-steam-edition" too
        bool OnlyLauncherWords(List<Evidence> evidence) => named.Any(t => evidence.All(e => e.Kind == EvidenceKind.NameToken
            && e.Data[EvidenceDataKeys.Tokens].Split(';').All(w => t.Anchors.LauncherWords.Contains(w, StringComparer.OrdinalIgnoreCase))));

        // S-06 (BUG-036-03): a folder which the program's own update file declares, or its "<name>-desktop" folder in .config, is not
        // given away to "Telegram Desktop" by that one word. Both kinds are emitted only after the checks of F-029 FR-1a / FR-1b.
        // The removed program must be tied to the folder by more than that word itself (S9-1: "desktop-updater" is anybody's).
        var own = target is FileSystemTarget { IsDirectory: true }
            && proof?.FirstOrDefault(e => e.Kind is EvidenceKind.ElectronUpdaterCache or EvidenceKind.UserConfigFolder) is { } proven
            && _index.Targets.All.Any(t => t.Anchors.Program == proven.Program && HasOwnWord(t.Anchors.Name, name));

        // S-06, F-057 FR-13: after a refused uninstaller a likeness of the name alone (a Store package "Microsoft Edge") does not
        // take the program's OWN Uninstall key away. A path, a reference to an exe or a product code still does.
        var ownKey = target is RegistryKeyTarget uninstall && _index.Targets.Primary.Anchors is { IsAfterRefusal: true } refused
            && refused.OwnUninstallKeys.Contains(uninstall.Key);

        var conflicts = new List<(Subject Subject, List<Evidence> Evidence)>();
        foreach (var (subject, evidence) in found)
        {
            if (ownKey && evidence.All(e => e.Kind is EvidenceKind.ExactProgramName or EvidenceKind.ExactPublisherName
                or EvidenceKind.CommonPublisherName or EvidenceKind.NameToken))
            {
                continue;
            }

            if (OnlyLauncherWords(evidence) || (own && SharesOnlyDesktop(subject.Name, evidence, name)))
            {
                continue;
            }

            var level = evidence.Max(e => e.Confidence);
            if (level >= Confidence.Medium || confidence < Confidence.High)
            {
                conflicts.Add((subject, evidence));
            }
        }

        return [.. conflicts.OrderBy(c => c.Subject.Order).Select(c => new ConflictingProgram(c.Subject.Id, c.Subject.DisplayName, c.Evidence))];
    }

    private const string DesktopWord = "desktop";

    /// <summary>A word of the program's name other than "desktop" is inside the folder name.</summary>
    private static bool HasOwnWord(NameProfile program, string folder)
    {
        var compact = NameWords.Compact(folder);
        return program.ProgramTokens.Any(t => !t.Equals(DesktopWord, StringComparison.OrdinalIgnoreCase)
            && compact.Contains(t, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The whole evidence is the word "desktop", and no other word of the program's name or publisher — of any length, stop
    /// words aside — is anywhere inside the folder name ("joplinapp" hides "Joplin" of "Joplin Desktop").</summary>
    private static bool SharesOnlyDesktop(NameProfile other, List<Evidence> evidence, string folder)
    {
        if (!evidence.All(e => e.Kind == EvidenceKind.NameToken
            && e.Data[EvidenceDataKeys.Tokens].Split(';').All(t => t.Equals(DesktopWord, StringComparison.OrdinalIgnoreCase))))
        {
            return false;
        }

        var compact = NameWords.Compact(folder);
        foreach (var text in new[] { other.CleanName, other.CleanPublisher })
        {
            foreach (var word in new NameWords(text))
            {
                var part = text.Substring(word.Start, word.Length);
                if (!part.Equals(DesktopWord, StringComparison.OrdinalIgnoreCase) && !StopWords.Default.Contains(part)
                    && compact.Contains(part, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private void Register(Subject subject, IEnumerable<string> productCodes, IEnumerable<string> packages, IEnumerable<NormalizedPath> executables)
    {
        foreach (var form in subject.Name.ExactNameForms)
        {
            AddTo(_exactNames, form, subject);
        }

        foreach (var form in subject.Name.ExactPublisherForms)
        {
            AddTo(_publishers, form, subject);
        }

        foreach (var token in subject.Name.ProgramTokens.Concat(subject.Name.PublisherTokens))
        {
            AddTo(_tokens, token, subject);
        }

        // An exact common publisher gives Low (CommonPublisherName): the publisher itself is a key too (it is not a token when short).
        if (subject.Name.ExactPublisher is { } publisher && subject.Name.IsCommonPublisher)
        {
            AddTo(_tokens, publisher, subject);
        }

        foreach (var code in productCodes)
        {
            AddCode(code, subject, EvidenceKind.MsiProductCode);
        }

        foreach (var pfn in packages)
        {
            AddCode(pfn, subject, EvidenceKind.PackageFamilyName);
        }

        foreach (var exe in executables)
        {
            if (!_executables.TryGetValue(exe, out var list))
            {
                _executables[exe] = list = [];
            }

            if (!list.Contains(subject))
            {
                list.Add(subject);
            }
        }
    }

    private void AddCode(string code, Subject subject, EvidenceKind kind)
    {
        if (!_codes.TryGetValue(code, out var list))
        {
            _codes[code] = list = [];
        }

        if (!list.Contains((subject, kind)))
        {
            list.Add((subject, kind));
        }
    }

    private static void AddTo(Dictionary<string, List<Subject>> map, string key, Subject subject)
    {
        if (!map.TryGetValue(key, out var list))
        {
            map[key] = list = [];
        }

        if (list.Count == 0 || !ReferenceEquals(list[^1], subject))
        {
            list.Add(subject);
        }
    }

    private void AddOwners(NormalizedPath path, string source, Dictionary<Subject, List<Evidence>> found)
    {
        var owners = _index.GetOwners(path);
        foreach (var program in owners.Programs)
        {
            if (SubjectOf(program) is { } subject)
            {
                Add(found, subject, new Evidence(EvidenceKind.PathInsideInstallRoot, Confidence.High, subject.Id, source, [new(EvidenceDataKeys.Root, owners.Root!.Value)]));
            }
        }
    }

    private Subject? SubjectOf(IndexedProgram program)
    {
        if (program.Target is { } target)
        {
            return _excludedTargets.GetValueOrDefault(target);
        }

        return _foreign.GetValueOrDefault(program);
    }

    private static void Add(Dictionary<Subject, List<Evidence>> found, Subject subject, Evidence evidence)
    {
        if (!found.TryGetValue(subject, out var list))
        {
            found[subject] = list = [];
        }

        if (!list.Contains(evidence))
        {
            list.Add(evidence);
        }
    }

    private IEnumerable<Subject> NameCandidates(string name, NameSubject kind)
    {
        if (name.Length == 0)
        {
            return [];
        }

        var result = new HashSet<Subject>();
        var keys = new List<string> { name };
        if (kind == NameSubject.File && name.LastIndexOf('.') is > 0 and var dot)
        {
            keys.Add(name[..dot]);
        }

        foreach (var key in keys.ToArray())
        {
            var collapsed = NameWords.CollapseWhitespace(key).ToString();
            keys.Add(collapsed);
            keys.Add(NameWords.Compact(collapsed));
        }

        foreach (var key in keys)
        {
            if (_exactNames.TryGetValue(key, out var exact))
            {
                result.UnionWith(exact);
            }

            if (_publishers.TryGetValue(key, out var publishers))
            {
                result.UnionWith(publishers);
            }

            if (_tokens.TryGetValue(key, out var whole))
            {
                result.UnionWith(whole);
            }
        }

        foreach (var word in new NameWords(name))
        {
            if (word.RuneCount >= MinTokenLength && _tokens.TryGetValue(name.Substring(word.Start, word.Length), out var tokens))
            {
                result.UnionWith(tokens);
            }
        }

        return result;
    }

    private static (string Name, NameSubject Kind) NameOf(FindingTarget target) => target switch
    {
        FileSystemTarget file => (file.Path.IsVolumeRoot ? string.Empty : file.Path.Name, file.IsDirectory ? NameSubject.Directory : NameSubject.File),
        RegistryKeyTarget key => (key.Key.IsHiveRoot ? string.Empty : key.Key.Name, NameSubject.RegistryKey),
        RegistryValueTarget value => (value.ValueName, NameSubject.RegistryKey),
        AssociationResetTarget reset => (reset.ProgId, NameSubject.RegistryKey),
        ServiceTarget service => (service.ServiceName, NameSubject.RegistryKey),
        ScheduledTaskTarget task => (task.TaskPath[(task.TaskPath.LastIndexOf('\\') + 1)..], NameSubject.RegistryKey),
        FirewallRuleTarget rule => (rule.RuleId, NameSubject.RegistryKey),
        _ => (string.Empty, NameSubject.RegistryKey),
    };

    private sealed class Subject(int order, ProgramId id, string displayName, NameProfile name)
    {
        public int Order { get; } = order;

        public ProgramId Id { get; } = id;

        public string DisplayName { get; } = displayName;

        public NameProfile Name { get; } = name;
    }
}
