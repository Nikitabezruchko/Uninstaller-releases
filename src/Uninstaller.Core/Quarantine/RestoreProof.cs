using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Quarantine;

/// <summary>
/// P-94: the fingerprint of a restored file, folder or link - taken right after the restore (a rename keeps the identity) and compared
/// before the object is removed again (S-14). A file: volume, file id, size, write time. A folder: its identity and a hash of the whole
/// tree (names, identities, sizes and write times of files; folder times do not count). Null - it cannot be told.
/// </summary>
internal static class RestoreProof
{
    /// <param name="without">Objects inside the folder (full paths) left out of the hash, with everything below them.</param>
    public static string? Capture(IFileSystem files, string path, IReadOnlySet<string>? without = null, CancellationToken token = default)
    {
        try
        {
            if (files.GetQuarantineSource(path) is not { } entry || files.GetQuarantineSourceIdentity(path) is not { } identity)
            {
                return null;
            }

            var id = string.Create(CultureInfo.InvariantCulture, $"{identity.VolumeSerialNumber:x}:{identity.FileId:x}");
            if (entry.IsReparsePoint)
            {
                return "L|" + id;
            }

            if (!entry.IsDirectory)
            {
                return string.Create(CultureInfo.InvariantCulture, $"F|{id}|{entry.Length}|{entry.LastWriteTimeUtc.UtcTicks}");
            }

            return Tree(files, path, without, token) is { } tree ? "D|" + id + "|" + tree : null;
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            return null;
        }
    }

    private static string? Tree(IFileSystem files, string root, IReadOnlySet<string>? without, CancellationToken token)
    {
        var lines = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var folder))
        {
            foreach (var child in files.ListQuarantineSource(folder))
            {
                token.ThrowIfCancellationRequested();
                if (without?.Contains(child.Path) == true)
                {
                    continue;
                }

                if (files.GetQuarantineSourceIdentity(child.Path) is not { } identity)
                {
                    return null;
                }

                var relative = child.Path[root.Length..].ToUpperInvariant();
                if (child.IsReparsePoint)
                {
                    lines.Add(string.Create(CultureInfo.InvariantCulture, $"{relative}|L|{identity.FileId:x}"));
                }
                else if (child.IsDirectory)
                {
                    lines.Add(string.Create(CultureInfo.InvariantCulture, $"{relative}|D|{identity.FileId:x}"));
                    pending.Push(child.Path);
                }
                else
                {
                    lines.Add(string.Create(CultureInfo.InvariantCulture,
                        $"{relative}|F|{identity.FileId:x}|{child.Length}|{child.LastWriteTimeUtc.UtcTicks}"));
                }
            }
        }

        lines.Sort(StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
    }
}
