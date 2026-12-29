using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Safety;

/// <summary>One EnumerateDirectory answer: children by name (ordinal ignore case — twins are kept apart), the quarantine
/// marker, or the error category. Immutable.</summary>
internal sealed class DirectoryListing
{
    private readonly Dictionary<string, List<FileSystemEntry>> _byName;

    private DirectoryListing(string path, Dictionary<string, List<FileSystemEntry>> byName, FileSystemEntry? marker, IoErrorKind? error)
    {
        Path = path;
        _byName = byName;
        Marker = marker;
        Error = error;
    }

    public string Path { get; }

    /// <summary>Null if listed successfully.</summary>
    public IoErrorKind? Error { get; }

    /// <summary>A child named <see cref="QuarantineMarker.FileName"/> (any case, any type).</summary>
    public FileSystemEntry? Marker { get; }

    /// <summary>SystemIoException is captured as <see cref="Error"/>; anything else propagates (CheckFailed).</summary>
    public static DirectoryListing Load(IFileSystem fileSystem, string path, string? childName = null, bool literal = false)
    {
        IReadOnlyList<FileSystemEntry> entries;
        try
        {
            entries = literal && path.Length > 3 ? fileSystem.ListQuarantineSource(path) : fileSystem.EnumerateDirectory(path);
        }
        catch (SystemIoException e)
        {
            return new DirectoryListing(path, [], null, e.Kind);
        }

        var byName = new Dictionary<string, List<FileSystemEntry>>(StringComparer.OrdinalIgnoreCase);
        FileSystemEntry? marker = null;
        foreach (var entry in entries)
        {
            if (entry.Name.Equals(QuarantineMarker.FileName, StringComparison.OrdinalIgnoreCase))
            {
                marker ??= entry;
            }

            // A listing read for one name is never reused. Keep all twins of that segment, not a bucket for each sibling.
            if (childName is not null && !entry.Name.Equals(childName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!byName.TryGetValue(entry.Name, out var list))
            {
                list = [];
                byName[entry.Name] = list;
            }

            list.Add(entry);
        }

        return new DirectoryListing(path, byName, marker, null);
    }

    /// <summary>Children whose names equal <paramref name="name"/> ignoring case (two or more — case twins).</summary>
    public IReadOnlyList<FileSystemEntry> Find(string name) => _byName.TryGetValue(name, out var list) ? list : [];
}
