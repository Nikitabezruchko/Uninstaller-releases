using System.Windows;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Uninstaller.App.Screens.Report;

/// <summary>F-094 FR-2: the file dialog and the clipboard (UI thread). A seam for tests.</summary>
public interface IReportPicker
{
    IReadOnlyList<string> PickImages();

    /// <summary>The picture of the clipboard, frozen and opaque (any thread may encode it); null — there is none.</summary>
    BitmapSource? ReadClipboardImage();
}

public sealed class WpfReportPicker : IReportPicker
{
    public IReadOnlyList<string> PickImages()
    {
        var dialog = new OpenFileDialog { Multiselect = true, Filter = "PNG, JPEG|*.png;*.jpg;*.jpeg" };
        return dialog.ShowDialog() == true ? dialog.FileNames : [];
    }

    public BitmapSource? ReadClipboardImage()
    {
        try
        {
            return Clipboard.ContainsImage() && Clipboard.GetImage() is { } image
                ? ScreenshotEncoder.Opaque(image)
                : null;
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.ExternalException or NotSupportedException or InvalidOperationException)
        {
            return null; // the clipboard is held by another program
        }
    }
}
