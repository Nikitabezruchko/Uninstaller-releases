namespace Uninstaller.Core.Anchors;

/// <summary>
/// Stop words (F-010 FR-6, S-07): never tokens. Immutable, thread-safe; ordinal ignore case (FR-7), span lookup. Extending the list
/// changes no logic (AC-19).
/// </summary>
public sealed class StopWords
{
    // S-07 list.
    private static readonly string[] S07Words =
    [
        "microsoft", "windows", "common", "update", "updater", "software", "games", "game", "app", "apps", "application", "data",
        "program", "programs", "files", "system", "setup", "install", "installer", "launcher", "client", "service", "services",
        "helper", "tools", "runtime", "x64", "x86",
    ];

    // F-010 FR-6 conservative additions; "systems" — P-04 design §5 p.4 (AC-15: "Data Systems" is a common publisher).
    private static readonly string[] AdditionalWords =
    [
        "uninstall", "uninstaller", "driver", "drivers", "edition", "studio", "version", "plugin", "plugins", "support", "shared",
        "user", "users", "local", "cache", "temp", "settings", "config", "manager", "center", "tool", "utility", "utilities", "free",
        "professional", "home", "standard", "premium", "bit", "english", "russian", "systems",
    ];

    private readonly HashSet<string> _words;
    private readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> _lookup;

    /// <exception cref="ArgumentException">A null element.</exception>
    public StopWords(IEnumerable<string> words)
    {
        ArgumentNullException.ThrowIfNull(words);
        _words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var word in words)
        {
            if (word is null)
            {
                throw new ArgumentException("A stop word is null.", nameof(words));
            }

            _words.Add(word);
        }

        _lookup = _words.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    public static StopWords Default { get; } = new([.. S07Words, .. AdditionalWords]);

    /// <summary>A new list: this one + <paramref name="extra"/>.</summary>
    public StopWords With(IEnumerable<string> extra)
    {
        ArgumentNullException.ThrowIfNull(extra);
        return new StopWords([.. _words, .. extra]);
    }

    public bool Contains(ReadOnlySpan<char> word) => _lookup.Contains(word);
}
