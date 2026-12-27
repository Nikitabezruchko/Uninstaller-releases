using Uninstaller.App.Localization;

namespace Uninstaller.App.Screens.Programs;

/// <summary>F-022 FR-7: "N programs · X" over the rows visible now; unknown sizes are not counted, nothing marks them.</summary>
public static class SummaryFormatter
{
    public static string Format(IReadOnlyCollection<ProgramRowViewModel> rows, ILocalizer l)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(l);
        long total = 0;
        foreach (var row in rows)
        {
            if (row.SortSize is { } size)
            {
                total += size;
            }
        }

        return l.Plural("Programs.Count", rows.Count) + " · " + RowFormatter.Bytes(total, l);
    }
}
