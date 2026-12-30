using System.Windows.Controls;
using System.Windows.Input;

namespace Uninstaller.App.Screens.Uninstall;

/// <summary>F-059. Code-behind: keys only (FR-13) — arrows are the list's own, Space toggles a box, Enter folds a group.</summary>
public partial class LeftoverResultsView : UserControl
{
    public LeftoverResultsView() => InitializeComponent();

    private void OnListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is Button || DataContext is not LeftoverResultsViewModel vm || List.SelectedItem is not ResultItem item)
        {
            return;
        }

        if (e.Key == Key.Space)
        {
            vm.ToggleCommand.Execute(item);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && item is ResultGroupItem group)
        {
            vm.ToggleCollapseCommand.Execute(group);
            e.Handled = true;

            // The list was rebuilt: the focus goes back to the header.
            List.SelectedItem = group;
            List.UpdateLayout();
            (List.ItemContainerGenerator.ContainerFromItem(group) as ListBoxItem)?.Focus();
        }
    }
}
