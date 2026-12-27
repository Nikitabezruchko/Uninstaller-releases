using CommunityToolkit.Mvvm.ComponentModel;
using Uninstaller.Core.Programs;

namespace Uninstaller.App.Screens.Programs;

/// <summary>The program selected in the list (F-022 FR-9); the inspector (F-025) reads it. null — nothing selected.</summary>
public sealed class ProgramSelection : ObservableObject
{
    public InstalledProgram? Current { get; private set; }

    internal void Set(InstalledProgram? program)
    {
        if (ReferenceEquals(Current, program))
        {
            return;
        }

        Current = program;
        OnPropertyChanged(nameof(Current));
    }
}
