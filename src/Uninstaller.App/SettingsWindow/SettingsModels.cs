using CommunityToolkit.Mvvm.ComponentModel;

namespace Uninstaller.App.SettingsWindow;

/// <summary>An item of a list of the form; the label is already localized and changes with the language of the open window.</summary>
public sealed class SettingsOption<T>(T value, string label) : ObservableObject
{
    private string _label = label;

    public T Value { get; } = value;

    public string Label
    {
        get => _label;
        set => SetProperty(ref _label, value);
    }
}

public enum ThresholdUnit
{
    Mb,
    Gb,
}

/// <summary>Answer of <see cref="QuarantineFolderChecker"/>: <see cref="Error"/> is localized text, null when the folder is acceptable.</summary>
public sealed record FolderCheck(bool IsAcceptable, string? Error)
{
    public static FolderCheck Ok { get; } = new(true, null);
}

public enum SettingsSaveStatus
{
    Saved,

    /// <summary>The stored value is already that: nothing was written.</summary>
    Unchanged,
    Failed,

    /// <summary>The folder changed, but an operation that uses the quarantine has started meanwhile (FR-8).</summary>
    OperationRunning,
}

public sealed record SaveOutcome(SettingsSaveStatus Status, string? Message = null);

/// <summary>The folder was accepted by the guard: the caller asks the user (FR-6) and saves. A null result of the dialog means the window
/// is closed (cross, Esc, application exit).</summary>
public sealed record SettingsDialogResult(string Folder);
