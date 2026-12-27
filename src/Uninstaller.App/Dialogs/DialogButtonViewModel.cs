using CommunityToolkit.Mvvm.Input;

namespace Uninstaller.App.Dialogs;

/// <summary>A dialog button. IsDanger — destructive/irreversible: never the default (FR-10). IsCancel — the safe way out.</summary>
public sealed record DialogButtonViewModel(string Label, bool IsPrimary, bool IsDanger, bool IsCancel, IRelayCommand Command);
