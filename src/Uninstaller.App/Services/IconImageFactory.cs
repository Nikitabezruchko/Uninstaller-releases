using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.App.Services;

/// <summary>F-021 FR-5: <see cref="IconData"/> → a frozen image, built off the UI thread so the UI only assigns it.</summary>
public sealed class IconImageFactory
{
    private const double Dpi = 96;

    /// <summary>null when the data cannot be decoded (the placeholder stays).</summary>
    public ImageSource? Create(IconData data, int targetPixels = 0)
    {
        ArgumentNullException.ThrowIfNull(data);
        try
        {
            BitmapSource image;
            if (data.Format == IconFormat.Bgra32)
            {
                if (data.Width <= 0 || data.Height <= 0 || data.Bytes.Length < data.Width * data.Height * 4)
                {
                    return null;
                }

                image = BitmapSource.Create(data.Width, data.Height, Dpi, Dpi, PixelFormats.Bgra32, null, data.Bytes, data.Width * 4);
            }
            else
            {
                // A store logo is often 300+ px: decode it at the size it is shown (memory).
                using var stream = new MemoryStream(data.Bytes);
                var decoded = new BitmapImage();
                decoded.BeginInit();
                decoded.CacheOption = BitmapCacheOption.OnLoad;
                decoded.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
                decoded.StreamSource = stream;
                if (targetPixels > 0)
                {
                    decoded.DecodePixelWidth = targetPixels;
                }

                decoded.EndInit();
                image = decoded;
            }

            image.Freeze();
            return image;
        }
        catch (Exception e) when (e is NotSupportedException or FileFormatException or ArgumentException or InvalidOperationException or IOException)
        {
            return null;
        }
    }
}
