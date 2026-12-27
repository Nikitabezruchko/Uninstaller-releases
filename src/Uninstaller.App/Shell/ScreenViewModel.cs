using CommunityToolkit.Mvvm.ComponentModel;

namespace Uninstaller.App.Shell;

/// <summary>Base of every screen of the centre area; the view is found by the ViewModel type (ADR-007 p.3).</summary>
public abstract class ScreenViewModel : ObservableObject;

/// <summary>The start placeholder (F-013 FR-12), replaced by the programs screen (F-022) with addToHistory=false.</summary>
public sealed class EmptyScreenViewModel : ScreenViewModel;

/// <summary>A screen that can re-read its data on F5 (F-026 FR-8).</summary>
public interface IRefreshableScreen
{
    void Refresh();
}
