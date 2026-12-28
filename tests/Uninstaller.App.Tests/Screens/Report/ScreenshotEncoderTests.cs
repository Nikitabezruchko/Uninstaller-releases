using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Uninstaller.App.Screens.Report;

namespace Uninstaller.App.Tests.Screens.Report;

public sealed class ScreenshotEncoderTests
{
    private static BitmapSource Noise(int width, int height, PixelFormat format)
    {
        var pixels = new byte[width * height * 4];
        new Random(1).NextBytes(pixels);
        for (var i = 3; i < pixels.Length; i += 4)
        {
            pixels[i] = 0; // as some clipboard bitmaps: the alpha channel is all zeros
        }

        var picture = BitmapSource.Create(width, height, 96, 96, format, null, pixels, width * 4);
        picture.Freeze();
        return picture;
    }

    private static BitmapFrame Decode(byte[] data) =>
        BitmapDecoder.Create(new MemoryStream(data), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];

    [Fact]
    public void F094_AC5_ALargePictureIsMadeSmaller()
    {
        var source = ScreenshotEncoder.Encode(new PngBitmapEncoder(), ScreenshotEncoder.Opaque(Noise(4000, 3000, PixelFormats.Bgra32)));

        var image = ScreenshotEncoder.Prepare(source)!;

        Assert.True(image.Data.Length <= ScreenshotEncoder.MaxBytes);
        var frame = Decode(image.Data);
        Assert.True(Math.Max(frame.PixelWidth, frame.PixelHeight) <= ScreenshotEncoder.MaxSide);
    }

    [Fact]
    public void F094_FR4_MetadataIsRemoved_AndThePhotoIsTurnedUpright()
    {
        var metadata = new BitmapMetadata("jpg") { Author = new(new List<string> { "Olga Petrova" }) };
        metadata.SetQuery("/app1/ifd/{ushort=274}", (ushort)6); // turned by 90 degrees
        var encoder = new JpegBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(Noise(40, 20, PixelFormats.Bgr32), null, metadata, null));
        using var source = new MemoryStream();
        encoder.Save(source);
        Assert.True(source.ToArray().AsSpan().IndexOf("Olga Petrova"u8) >= 0);

        var image = ScreenshotEncoder.Prepare(source.ToArray())!;

        Assert.True(image.Data.AsSpan().IndexOf("Olga"u8) < 0);
        var frame = Decode(image.Data);
        Assert.Equal((20, 40), (frame.PixelWidth, frame.PixelHeight));
    }

    [Fact]
    public void F094_FR2_APastedPictureWithoutAlphaIsOpaque_AndOtherBytesAreRefused()
    {
        var pasted = ScreenshotEncoder.Encode(new PngBitmapEncoder(), ScreenshotEncoder.Opaque(Noise(20, 20, PixelFormats.Bgra32)));
        var converted = new FormatConvertedBitmap(Decode(ScreenshotEncoder.Prepare(pasted)!.Data), PixelFormats.Bgra32, null, 0);
        var pixels = new byte[20 * 20 * 4];
        converted.CopyPixels(pixels, 80, 0);

        Assert.All(Enumerable.Range(0, 400), i => Assert.Equal(255, pixels[(i * 4) + 3]));
        Assert.Null(ScreenshotEncoder.Prepare("not a picture"u8.ToArray()));
        Assert.Null(ScreenshotEncoder.Prepare([0x89, 0x50, 0x4E, 0x47, 1, 2, 3]));
    }
}
