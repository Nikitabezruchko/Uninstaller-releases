using System.Globalization;
using Uninstaller.Core.Programs;

namespace Uninstaller.App.Screens.Programs;

/// <summary>F-024 FR-1/FR-2: every word must be found in the name or the publisher; substring, case-insensitive by culture, "ё" is not "е" (no IgnoreNonSpace).</summary>
public static class ProgramFilter
{
    public static bool Matches(InstalledProgram program, IReadOnlyList<string> words, CompareInfo compare)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(words);
        ArgumentNullException.ThrowIfNull(compare);
        var publisher = program.Data.Publisher;
        foreach (var word in words)
        {
            var found = compare.IndexOf(program.DisplayName, word, CompareOptions.IgnoreCase) >= 0
                || (publisher is not null && compare.IndexOf(publisher, word, CompareOptions.IgnoreCase) >= 0);
            if (!found)
            {
                return false;
            }
        }

        return true;
    }
}
