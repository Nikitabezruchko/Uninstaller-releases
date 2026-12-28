using System.IO.Compression;
using System.Text;

namespace Uninstaller.Core.Reports;

/// <summary>A screenshot already brought to its size. It goes as it is, under a neutral name.</summary>
/// <param name="Extension">"png" or "jpg".</param>
public sealed record ReportImage(byte[] Data, string Extension);

public sealed record ReportContent(
    string Description, string Details, IReadOnlyList<ReportLog> Logs, IReadOnlyList<ReportImage> Images);

public sealed record ReportEntry(string Name, long Size);

public sealed record ReportPackage(byte[] Zip, IReadOnlyList<ReportEntry> Entries);

/// <summary>F-094 FR-4, FR-5: masks all the text and packs one ZIP of at most <see cref="MaxZipBytes"/>; the oldest lines of the
/// logs and the journal are cut first.</summary>
public static class ReportPackager
{
    /// <summary>The same limit is checked by the receiver (src/FeedbackWorker).</summary>
    public const int MaxZipBytes = 8 * 1024 * 1024;

    public const int MaxDescriptionLength = 4000;
    public const int MaxImages = 5;

    private const int MaxDetailsChars = 2_000_000;

    public static ReportPackage Build(ReportContent content, PersonalDataMasker masker, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(masker);

        var description = masker.Mask(content.Description);
        var details = masker.Mask(content.Details);
        if (details.Length > MaxDetailsChars)
        {
            details = details[..MaxDetailsChars];
        }

        // Masked before anything is cut.
        var logs = content.Logs.Select(l => (l.Name, Lines: l.Lines.Select(line =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return masker.Mask(line);
        }).ToList())).ToList();
        var images = content.Images.Take(MaxImages).ToList();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var package = Pack(description, details, logs, images);
            if (package.Zip.Length <= MaxZipBytes)
            {
                return package;
            }

            var largest = logs.Where(l => l.Lines.Count > 0).OrderByDescending(l => l.Lines.Sum(s => (long)s.Length)).FirstOrDefault();
            if (largest.Lines is { } lines)
            {
                lines.RemoveRange(0, Math.Max(1, lines.Count / 4));
            }
            else if (images.Count > 0)
            {
                images.RemoveAt(images.Count - 1);
            }
            else
            {
                details = details[..(details.Length / 2)];
            }
        }
    }

    private static ReportPackage Pack(
        string description, string details, List<(string Name, List<string> Lines)> logs, List<ReportImage> images)
    {
        var entries = new List<ReportEntry>();
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, ReadOnlySpan<byte> data, CompressionLevel level)
            {
                using var stream = zip.CreateEntry(name, level).Open();
                stream.Write(data);
                entries.Add(new ReportEntry(name, data.Length));
            }

            Add("description.txt", Encoding.UTF8.GetBytes(description), CompressionLevel.Optimal);
            Add("report.txt", Encoding.UTF8.GetBytes(details), CompressionLevel.Optimal);
            foreach (var (name, lines) in logs.Where(l => l.Lines.Count > 0))
            {
                Add(name, Encoding.UTF8.GetBytes(string.Join('\n', lines)), CompressionLevel.Fastest);
            }

            for (var i = 0; i < images.Count; i++)
            {
                Add($"screenshot-{i + 1}.{images[i].Extension}", images[i].Data, CompressionLevel.NoCompression);
            }
        }

        return new ReportPackage(buffer.ToArray(), entries);
    }
}
