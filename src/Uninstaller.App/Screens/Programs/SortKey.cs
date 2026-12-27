namespace Uninstaller.App.Screens.Programs;

public enum SortField
{
    Name,
    Publisher,
    Size,
    InstallDate,
}

/// <summary>Sort key and direction (F-024 FR-9, FR-10).</summary>
public readonly record struct SortSpec(SortField Field, bool Descending)
{
    public static SortSpec Default => new(SortField.Name, false);

    /// <summary>The first click on a column: names ascending, size and date descending (biggest / newest first).</summary>
    public static SortSpec FirstClick(SortField field) => new(field, field is SortField.Size or SortField.InstallDate);

    /// <summary>A click on the column: the same key reverses the direction, another key starts with its first-click direction.</summary>
    public SortSpec Click(SortField field) => field == Field ? this with { Descending = !Descending } : FirstClick(field);
}
