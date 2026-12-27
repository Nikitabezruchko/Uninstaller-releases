namespace Uninstaller.Core.Abstractions;

public enum IconFormat
{
    /// <summary>Raw pixels, 4 bytes per pixel in B, G, R, A order, top-down rows, straight (not premultiplied) alpha.</summary>
    Bgra32,

    /// <summary>An encoded PNG file, bytes as stored (Store package logos).</summary>
    Png,
}

/// <summary>An extracted icon. For <see cref="IconFormat.Bgra32"/> Bytes.Length == Width * Height * 4; for <see cref="IconFormat.Png"/> Width/Height are 0 (the decoder reads them).</summary>
public sealed record IconData(IconFormat Format, byte[] Bytes, int Width, int Height);

/// <summary>
/// Read-only icon extraction (F-021, ADR-012). Synchronous primitives (ADR-002); callers use them from a background thread only.
/// Implementations read resources of a file as data: no code of the file is loaded for execution or started (F-021 FR-3).
/// </summary>
public interface IIconExtractor
{
    /// <summary>
    /// null — there is no such icon (index/resource not found). resourceIndex &gt;= 0 — ordinal of the icon group; &lt; 0 — resource id
    /// (-101 means 101). pixelSize — a square; the nearest variant that is not smaller, then scaled (F-021 FR-6).
    /// </summary>
    /// <exception cref="SystemIoException">NotFound, AccessDenied, Other (a damaged file).</exception>
    IconData? ExtractFromFile(string path, int resourceIndex, int pixelSize);

    /// <summary>A Store package logo: the PNG variant (name.scale-N / name.targetsize-N) that fits pixelSize best; bytes as stored. null — no such file.</summary>
    /// <exception cref="SystemIoException">AccessDenied, Other.</exception>
    IconData? ReadImageFile(string path, int pixelSize);
}
