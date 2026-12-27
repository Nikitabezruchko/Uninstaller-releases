namespace Uninstaller.App.Dialogs;

public enum DialogSeverity
{
    Info,
    Warning,
    Error,
}

/// <summary>"OK" / "yes". Cancel is never an instance of it: cancel is a null result (S-12).</summary>
public sealed record DialogAck
{
    private DialogAck()
    {
    }

    public static DialogAck Instance { get; } = new();
}

/// <summary>The value of the chosen option of a choice dialog.</summary>
public sealed record Choice<TValue>(TValue Value);

/// <summary>One option of a choice dialog; the texts are already localized by the caller.</summary>
public sealed record ChoiceOption<TValue>(TValue Value, string Label, string? Explanation = null, bool IsPrimary = false, bool IsDanger = false);

/// <summary>A line of the group block of a dialog: the name of an option and its explanation.</summary>
public sealed record DialogDetail(string Label, string? Explanation);

/// <summary>The default body of a dialog: severity icon, text and the group block of details.</summary>
public sealed record DialogTextBody(string? Message, DialogSeverity? Severity, IReadOnlyList<DialogDetail> Details)
{
    public bool HasMessage => !string.IsNullOrEmpty(Message);

    public bool HasDetails => Details.Count > 0;
}
