using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Uninstaller.App.Screens.Report;

/// <summary>Code-behind: keys and focus only.</summary>
public partial class ReportTemplates : ResourceDictionary
{
    public ReportTemplates() => InitializeComponent();

    // After the card has picked its own focus (input priority): typing starts in the text.
    private void OnTextShown(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && sender is TextBox box)
        {
            box.Dispatcher.BeginInvoke(DispatcherPriority.Background, () => box.Focus());
        }
    }

    // Ctrl+V with a picture in the clipboard attaches it; text is pasted as usual.
    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && sender is FrameworkElement { DataContext: ReportFormViewModel form }
            && ClipboardHasOnlyImage() && form.PasteCommand.CanExecute(null))
        {
            form.PasteCommand.Execute(null);
            e.Handled = true;
        }
    }

    private static bool ClipboardHasOnlyImage()
    {
        try
        {
            return Clipboard.ContainsImage() && !Clipboard.ContainsText();
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            return false;
        }
    }
}
