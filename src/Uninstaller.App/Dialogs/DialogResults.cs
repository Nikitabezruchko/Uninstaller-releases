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

/// <summary>The answer of a dialog with several answers.</summary>
public sealed record Choice<TValue>(TValue Value);

/// <summary>A line of the group block of a dialog: a name and its explanation.</summary>
public sealed record DialogDetail(string Label, string? Explanation);

/// <summary>The default body of a dialog: severity icon, text and the group block of details.</summary>
public sealed record DialogTextBody(string? Message, DialogSeverity? Severity, IReadOnlyList<DialogDetail> Details)
{
    public bool HasMessage => !string.IsNullOrEmpty(Message);

    public bool HasDetails => Details.Count > 0;
}
