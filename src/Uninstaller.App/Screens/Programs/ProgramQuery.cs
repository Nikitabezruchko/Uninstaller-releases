using Uninstaller.Core.Programs;

namespace Uninstaller.App.Screens.Programs;

/// <summary>Search text, sorting and (F-023) a category predicate. Category == null: all programs.</summary>
public sealed record ProgramQuery(string Text, SortSpec Sort, Func<InstalledProgram, bool>? Category = null)
{
    public static ProgramQuery Default { get; } = new(string.Empty, SortSpec.Default);

    /// <summary>Words of the text (split on white space; empty — no filter), F-024 FR-2.</summary>
    public IReadOnlyList<string> Words => (Text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
}
