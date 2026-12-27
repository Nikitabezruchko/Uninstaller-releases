using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Uninstaller.App.Dialogs;

/// <summary>The dialog card (F-014 FR-2..FR-4, FR-9, FR-10). Code-behind: keys and focus only; the logic is in the dialog ViewModel.</summary>
public partial class DialogCard : UserControl
{
    public DialogCard() => InitializeComponent();

    /// <summary>Esc cancels; Enter presses the default button when no focused control took the key (a dangerous button is never the default).</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || DataContext is not DialogViewModel dialog)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            dialog.CancelCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && dialog.AcceptDefaultCommand.CanExecute(null))
        {
            dialog.AcceptDefaultCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>Focus goes to the default button, otherwise to the first element (FR-9).</summary>
    public void FocusDefault()
    {
        UpdateLayout();
        if (DataContext is DialogViewModel { DefaultButton: { } defaultButton }
            && Descendants<Button>(ButtonsHost).FirstOrDefault(b => ReferenceEquals(b.DataContext, defaultButton)) is { } button
            && button.Focus())
        {
            return;
        }

        MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent)
        where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var nested in Descendants<T>(child))
            {
                yield return nested;
            }
        }
    }
}
