using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Uninstaller.App.SettingsWindow;

/// <summary>
/// F-062 FR-3: runs a command when the input of a text box has ended: the focus moved on inside the window, or Enter. Logical focus:
/// switching to another application or opening the box's menu does not count. Closing the window is handled by the dialog.
/// </summary>
public static class CommitOnLeave
{
    public static readonly DependencyProperty CommandProperty = DependencyProperty.RegisterAttached(
        "Command", typeof(ICommand), typeof(CommitOnLeave), new PropertyMetadata(null, OnCommandChanged));

    /// <summary>For a box whose command may replace the window: nothing runs when the focus moves to a button, so the click is not
    /// lost. The button (or the closing of the window) takes over.</summary>
    public static readonly DependencyProperty WaitsForButtonsProperty = DependencyProperty.RegisterAttached(
        "WaitsForButtons", typeof(bool), typeof(CommitOnLeave), new PropertyMetadata(false));

    public static bool GetWaitsForButtons(TextBox box) => (bool?)box?.GetValue(WaitsForButtonsProperty) == true;

    public static void SetWaitsForButtons(TextBox box, bool value) => box?.SetValue(WaitsForButtonsProperty, value);

    public static ICommand? GetCommand(TextBox box) => (ICommand?)box?.GetValue(CommandProperty);

    public static void SetCommand(TextBox box, ICommand? value) => box?.SetValue(CommandProperty, value);

    private static void OnCommandChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not TextBox box)
        {
            return;
        }

        box.LostFocus -= OnLostFocus;
        box.KeyDown -= OnKeyDown;
        if (e.NewValue is not null)
        {
            box.LostFocus += OnLostFocus;
            box.KeyDown += OnKeyDown;
        }
    }

    private static void OnLostFocus(object sender, RoutedEventArgs e)
    {
        var box = (TextBox)sender;
        if (GetWaitsForButtons(box) && FocusManager.GetFocusedElement(FocusManager.GetFocusScope(box)) is Button)
        {
            return;
        }

        Run(box);
    }

    private static void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Run((TextBox)sender);
            e.Handled = true;
        }
    }

    private static void Run(TextBox box)
    {
        if (GetCommand(box) is { } command && command.CanExecute(null))
        {
            command.Execute(null);
        }
    }
}
