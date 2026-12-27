using System.Globalization;

namespace Uninstaller.App.Screens.Programs;

/// <summary>
/// F-022 FR-2, F-024 FR-10…FR-13. Rows with an unknown key value are always last, in either direction. Ties: name ascending, then id
/// (ordinal), so the order is total and stable between equal snapshots. Names compare by the collation keys of the interface culture.
/// </summary>
public sealed class ProgramSorter(CultureInfo culture, SortSpec spec) : IComparer<ProgramRowViewModel>
{
    public int Compare(ProgramRowViewModel? x, ProgramRowViewModel? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }

        ArgumentNullException.ThrowIfNull(x);
        ArgumentNullException.ThrowIfNull(y);
        var sign = spec.Descending ? -1 : 1;
        var result = spec.Field switch
        {
            SortField.Name => (sign * CompareKeys(x.SortKeys(culture).Name, y.SortKeys(culture).Name)) is not 0 and var byName
                ? byName
                : CompareKeys(x.SortKeys(culture).Publisher, y.SortKeys(culture).Publisher), // FR-2: then the publisher
            SortField.Publisher => Unknown(x.Publisher is null, y.Publisher is null) ?? sign * CompareKeys(x.SortKeys(culture).Publisher, y.SortKeys(culture).Publisher),
            SortField.Size => Unknown(x.SortSize is null, y.SortSize is null) ?? sign * Nullable.Compare(x.SortSize, y.SortSize),
            _ => Unknown(x.SortDate is null, y.SortDate is null) ?? sign * Nullable.Compare(x.SortDate, y.SortDate),
        };
        if (result != 0)
        {
            return result;
        }

        if (spec.Field != SortField.Name)
        {
            var byName = CompareKeys(x.SortKeys(culture).Name, y.SortKeys(culture).Name);
            if (byName != 0)
            {
                return byName;
            }
        }

        return string.CompareOrdinal(x.Id.Value, y.Id.Value);
    }

    private static int? Unknown(bool x, bool y) => x == y ? null : x ? 1 : -1;

    private static int CompareKeys(byte[] x, byte[] y) => x.AsSpan().SequenceCompareTo(y);
}
