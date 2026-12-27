namespace Uninstaller.App.Dialogs;

/// <summary>Which button Enter presses and where the focus starts (F-014 FR-10). A dangerous button is never chosen (S-12).</summary>
public static class DialogDefaults
{
    public static DialogButtonViewModel? Pick(IReadOnlyList<DialogButtonViewModel> buttons)
    {
        ArgumentNullException.ThrowIfNull(buttons);
        var primary = buttons.FirstOrDefault(b => b.IsPrimary && !b.IsDanger);
        if (primary is not null)
        {
            return primary;
        }

        return buttons.Any(b => b.IsDanger) ? buttons.FirstOrDefault(b => b.IsCancel && !b.IsDanger) : null;
    }
}
