using System.Diagnostics;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Icons;
using Uninstaller.Platform.IntegrationTests.Sandbox;

namespace Uninstaller.Platform.IntegrationTests.Icons;

/// <summary>
/// F-021 AC-16 (FR-3, FR-6). The only real files are copies placed in the test's own sandbox folder (S-17); the system file is only read.
/// </summary>
public sealed class WindowsIconExtractorTests : IDisposable
{
    private readonly TestSandbox _sandbox = new();
    private readonly WindowsIconExtractor _extractor;

    public WindowsIconExtractorTests()
    {
        _extractor = new WindowsIconExtractor(_sandbox.FileSystem);
    }

    public void Dispose() => _sandbox.Dispose();

    private string CopyOfSystemFile(string name, string newName)
    {
        var source = Path.Combine(System.Environment.SystemDirectory, name);
        var copy = Path.Combine(_sandbox.Directory, newName);
        File.Copy(source, copy);
        return copy;
    }

    [Fact]
    public void RealExecutable_GivesAnIconOfTheRequestedSize_WithoutRunningIt() // AC-16
    {
        var name = "iconprobe" + Guid.NewGuid().ToString("N")[..8];
        var copy = CopyOfSystemFile("cmd.exe", name + ".exe");

        var icon = _extractor.ExtractFromFile(copy, 0, 36);

        Assert.NotNull(icon);
        Assert.Equal(IconFormat.Bgra32, icon.Format);
        Assert.Equal((36, 36), (icon.Width, icon.Height));
        Assert.Equal(36 * 36 * 4, icon.Bytes.Length);
        Assert.Contains(Enumerable.Range(0, icon.Bytes.Length / 4), i => icon.Bytes[(i * 4) + 3] != 0);
        Assert.Empty(Process.GetProcessesByName(name)); // never started
        using var self = Process.GetCurrentProcess();
        Assert.DoesNotContain(self.Modules.Cast<ProcessModule>(), m => m.FileName.Contains(name, StringComparison.OrdinalIgnoreCase)); // nor loaded
    }

    [Fact]
    public void UnknownIndex_OrResource_IsNull()
    {
        var copy = CopyOfSystemFile("cmd.exe", "probe-index.exe");

        Assert.Null(_extractor.ExtractFromFile(copy, 9999, 36));
        Assert.Null(_extractor.ExtractFromFile(copy, -60000, 36));
    }

    [Fact]
    public void DamagedOrMissingFile_IsASystemIoException()
    {
        var damaged = Path.Combine(_sandbox.Directory, "damaged.exe");
        File.WriteAllBytes(damaged, [1, 2, 3, 4, 5, 6, 7, 8]);

        Assert.Throws<SystemIoException>(() => _extractor.ExtractFromFile(damaged, 0, 36));
        var missing = Assert.Throws<SystemIoException>(() => _extractor.ExtractFromFile(Path.Combine(_sandbox.Directory, "none.exe"), 0, 36));
        Assert.Equal(IoErrorKind.NotFound, missing.Kind);
    }

    [Fact]
    public void IcoWithSeveralSizes_GivesTheNearestNotSmaller_Scaled()
    {
        var ico = Path.Combine(_sandbox.Directory, "multi.ico");
        File.WriteAllBytes(ico, BuildIco(16, 32, 48));

        var exact = _extractor.ExtractFromFile(ico, 0, 32)!;
        var scaled = _extractor.ExtractFromFile(ico, 7, 36)!; // the index of an .ico file means nothing

        Assert.Equal((32, 32), (exact.Width, exact.Height));
        Assert.Equal((36, 36), (scaled.Width, scaled.Height));
        Assert.Equal(255, exact.Bytes[3]); // opaque pixel kept
    }

    [Fact]
    public void StoreLogo_ChoosesTheVariantByScale_AndReturnsPngBytesAsStored()
    {
        File.WriteAllBytes(Path.Combine(_sandbox.Directory, "Logo.png"), [1]);
        File.WriteAllBytes(Path.Combine(_sandbox.Directory, "Logo.scale-100.png"), [2]);
        File.WriteAllBytes(Path.Combine(_sandbox.Directory, "Logo.scale-200.png"), [3]);

        var icon = _extractor.ReadImageFile(Path.Combine(_sandbox.Directory, "Logo.png"), 54)!;

        Assert.Equal(IconFormat.Png, icon.Format);
        Assert.Equal([3], icon.Bytes); // 54 px at 44 px per 100 %: scale-200 is the first that is not smaller
        Assert.Null(_extractor.ReadImageFile(Path.Combine(_sandbox.Directory, "Missing.png"), 36));
    }

    [Fact]
    public void IconDirectory_ChoosesNotSmallerFirst_ThenTheBiggest()
    {
        var entries = new List<IconEntry> { new(16, 16, 32, 0, 1), new(32, 32, 8, 0, 2), new(32, 32, 32, 0, 3), new(256, 256, 32, 0, 4) };

        Assert.Equal(3, IconDirectory.Choose(entries, 20)!.Value.IdOrOffset);
        Assert.Equal(1, IconDirectory.Choose(entries, 16)!.Value.IdOrOffset);
        Assert.Equal(4, IconDirectory.Choose(entries, 300)!.Value.IdOrOffset);
        Assert.Null(IconDirectory.Choose([], 36));
        Assert.Empty(IconDirectory.ParseIcoFile([1, 2, 3]));
    }

    /// <summary>An .ico with one 32-bit opaque red image per size: BITMAPINFOHEADER (height doubled), pixels bottom-up, AND mask.</summary>
    private static byte[] BuildIco(params int[] sizes)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((ushort)0);
        writer.Write((ushort)1);
        writer.Write((ushort)sizes.Length);
        var images = sizes.Select(Image).ToList();
        var offset = 6 + (16 * sizes.Length);
        for (var i = 0; i < sizes.Length; i++)
        {
            writer.Write((byte)sizes[i]);
            writer.Write((byte)sizes[i]);
            writer.Write((byte)0);
            writer.Write((byte)0);
            writer.Write((ushort)1);
            writer.Write((ushort)32);
            writer.Write(images[i].Length);
            writer.Write(offset);
            offset += images[i].Length;
        }

        foreach (var image in images)
        {
            writer.Write(image);
        }

        return stream.ToArray();

        static byte[] Image(int size)
        {
            using var s = new MemoryStream();
            using var w = new BinaryWriter(s);
            w.Write(40);
            w.Write(size);
            w.Write(size * 2);
            w.Write((ushort)1);
            w.Write((ushort)32);
            w.Write(0);
            w.Write(size * size * 4);
            w.Write(0);
            w.Write(0);
            w.Write(0);
            w.Write(0);
            for (var i = 0; i < size * size; i++)
            {
                w.Write(0xFFFF0000u); // BGRA: opaque red
            }

            w.Write(new byte[((size + 31) / 32 * 4) * size]); // AND mask: all opaque
            return s.ToArray();
        }
    }
}
