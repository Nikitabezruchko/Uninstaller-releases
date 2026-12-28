using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Uninstaller.Core.Reports;

namespace Uninstaller.App.Screens.Report;

/// <summary>F-094 FR-2: PNG or JPEG only; a large picture is made smaller. Pure memory work, any thread.</summary>
public static class ScreenshotEncoder
{
    internal const int MaxSide = 1920;

    /// <summary>Five pictures of this size still leave room for the logs.</summary>
    internal const int MaxBytes = 1_200_000;

    public const int MaxSourceBytes = 40 * 1024 * 1024;

    private const long MaxSourcePixels = 100_000_000;

    /// <summary>Null — not a readable PNG or JPEG.</summary>
    public static ReportImage? Prepare(byte[] source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var png = source.AsSpan().StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47]);
        var jpeg = source.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]);
        if (!(png || jpeg) || source.Length > MaxSourceBytes)
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream(source, writable: false);
            // The size is read before the pixels: a tiny file may claim an enormous picture.
            var header = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            int width = header.PixelWidth, height = header.PixelHeight;
            if ((long)width * height > MaxSourcePixels)
            {
                return null;
            }

            stream.Position = 0;
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            // Always encoded again: the original bytes carry metadata (author, place).
            var upright = Upright(frame);
            var scale = Math.Min(1.0, (double)MaxSide / Math.Max(width, height));
            while (true)
            {
                var picture = scale < 1 ? new TransformedBitmap(upright, new ScaleTransform(scale, scale)) : upright;
                if (png)
                {
                    var lossless = Encode(new PngBitmapEncoder(), picture);
                    if (lossless.Length <= MaxBytes)
                    {
                        return new ReportImage(lossless, "png");
                    }
                }

                var lossy = Encode(new JpegBitmapEncoder { QualityLevel = 85 }, picture);
                if (lossy.Length <= MaxBytes || scale < 0.05)
                {
                    return new ReportImage(lossy, "jpg");
                }

                scale *= 0.75;
            }
        }
        catch (Exception e) when (e is NotSupportedException or FileFormatException or ArgumentException or InvalidOperationException or OverflowException
            or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    /// <summary>A photo lies on its side with a note about it in EXIF; the note goes away, so the picture is turned here.</summary>
    private static ushort Orientation(BitmapFrame frame)
    {
        try
        {
            return frame.Metadata is BitmapMetadata metadata && metadata.Format == "jpg"
                && metadata.GetQuery("/app1/ifd/{ushort=274}") is ushort value ? value : (ushort)1;
        }
        catch (Exception e) when (e is NotSupportedException or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return 1; // damaged EXIF: the picture is taken as it lies
        }
    }

    private static BitmapSource Upright(BitmapFrame frame)
    {
        var orientation = Orientation(frame);
        var (angle, mirror) = orientation switch
        {
            2 => (0, true),
            3 => (180, false),
            4 => (180, true),
            5 => (90, true),
            6 => (90, false),
            7 => (270, true),
            8 => (270, false),
            _ => (0, false),
        };
        BitmapSource picture = angle == 0 ? frame : new TransformedBitmap(frame, new RotateTransform(angle));
        return mirror ? new TransformedBitmap(picture, new ScaleTransform(-1, 1)) : picture;
    }

    /// <summary>A bitmap of the clipboard often has an alpha channel of zeros and would look blank: the channel is dropped.</summary>
    internal static BitmapSource Opaque(BitmapSource picture)
    {
        var opaque = new FormatConvertedBitmap(picture, PixelFormats.Bgr24, null, 0);
        opaque.Freeze();
        return opaque;
    }

    internal static byte[] Encode(BitmapEncoder encoder, BitmapSource picture)
    {
        // Explicit nulls: a frame taken from a decoder would otherwise keep its metadata.
        encoder.Frames.Add(BitmapFrame.Create(picture, null, null, null));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }
}
