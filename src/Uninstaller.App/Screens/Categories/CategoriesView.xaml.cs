using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Uninstaller.App.Screens.Categories;

public partial class CategoriesView : UserControl
{
    public CategoriesView() => InitializeComponent();

    // The list reports only a changed selection; a click on the selected item is passed on here.
    private void OnItemMouseDown(object sender, MouseButtonEventArgs e) => Choose(sender);

    private void OnItemKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space)
        {
            Choose(sender);
        }
    }

    private void Choose(object sender)
    {
        if (DataContext is ProgramCategoriesViewModel categories && sender is FrameworkElement { DataContext: CategoryItem item })
        {
            categories.Choose(item);
        }
    }
}
