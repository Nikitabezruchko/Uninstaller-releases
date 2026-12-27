using Microsoft.Extensions.Logging;
using Uninstaller.App.Localization;

namespace Uninstaller.App.Dialogs;

/// <summary>2–3 options with optional explanations, plus "Cancel". At most one option is primary (a configuration error otherwise).</summary>
public sealed class ChoiceDialogViewModel<TValue> : DialogViewModel<Choice<TValue>>
{
    public ChoiceDialogViewModel(
        ILocalizer localizer, string title, string message, IReadOnlyList<ChoiceOption<TValue>> options, ILogger? logger = null)
        : base(title, message, null, DetailsOf(options), logger)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        var buttons = options
            .Select(o => CreateButton(o.Label, () => Complete(new Choice<TValue>(o.Value)), o.IsPrimary, o.IsDanger))
            .Append(CreateButton(localizer["Dialog.Cancel"], Cancel, isCancel: true))
            .ToArray();
        SetButtons(buttons);
    }

    private static List<DialogDetail> DetailsOf(IReadOnlyList<ChoiceOption<TValue>> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Count is < 2 or > 3)
        {
            throw new ArgumentException("A choice dialog has two or three options.", nameof(options));
        }

        if (options.Count(o => o.IsPrimary) > 1)
        {
            throw new ArgumentException("At most one option can be primary.", nameof(options));
        }

        return [.. options.Where(o => !string.IsNullOrEmpty(o.Explanation)).Select(o => new DialogDetail(o.Label, o.Explanation))];
    }
}
