using System.Globalization;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Programs.Icons;

/// <summary>
/// F-021 FR-1/FR-2: where a program's icon comes from. Order: Store logo, DisplayIcon, the uninstaller exe INSIDE InstallLocation
/// (step 3 of the spec, MSI product icon, is skipped: Windows Installer gives no icon path to the catalog). A candidate is dropped when
/// it does not normalize or has an unexpanded %VAR% (S-19), lies on a volume that is not Fixed, or does not exist. The first two checks
/// do not touch the file system. Read-only. Thread-safe.
/// </summary>
public sealed class IconSourceResolver(PathNormalizer normalizer, ISystemEnvironment environment, IFileSystem fileSystem)
{
    private static readonly string[] IconExtensions = [".ico", ".exe", ".dll"];

    /// <summary>null — no usable source: the placeholder stays.</summary>
    public IconSource? Resolve(ProgramData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return FromLogo(data) ?? FromDisplayIcon(data) ?? FromUninstaller(data);
    }

    private IconSource? FromLogo(ProgramData data)
    {
        if (string.IsNullOrWhiteSpace(data.LogoPath))
        {
            return null;
        }

        var path = Usable(data.LogoPath, requireImageExtension: false);
        return path is null ? null : new IconSource(new IconKey(IconSourceKind.PackageLogo, path.Value, 0), data.Version ?? string.Empty);
    }

    private IconSource? FromDisplayIcon(ProgramData data)
    {
        if (data.DisplayIcon is not { } icon || !TrySplitDisplayIcon(icon.Value, out var rawPath, out var index))
        {
            return null;
        }

        var path = Usable(rawPath, requireImageExtension: true);
        if (path is null)
        {
            return null;
        }

        var isIco = path.Value.EndsWith(".ico", StringComparison.OrdinalIgnoreCase);
        return new IconSource(new IconKey(IconSourceKind.File, path.Value, isIco ? 0 : index), string.Empty);
    }

    private IconSource? FromUninstaller(ProgramData data)
    {
        if (data.UninstallString is not { } command || data.InstallLocation is not { } location)
        {
            return null;
        }

        var root = normalizer.Normalize(location.Value, PathInputKind.Text);
        if (!root.IsSuccess || root.Value.IsVolumeRoot)
        {
            return null;
        }

        foreach (var candidate in UninstallCommand.ExecutableCandidates(command.Value))
        {
            // Only a path inside the program's own folder: msiexec.exe and other shared uninstallers carry a foreign icon.
            var path = Usable(candidate, requireImageExtension: true, inside: root.Value);
            if (path is not null)
            {
                return new IconSource(new IconKey(IconSourceKind.File, path.Value, 0), string.Empty);
            }
        }

        return null;
    }

    private NormalizedPath? Usable(string raw, bool requireImageExtension, NormalizedPath? inside = null)
    {
        var normalized = normalizer.Normalize(raw, PathInputKind.Text);
        if (!normalized.IsSuccess)
        {
            return null; // empty, relative, unexpanded %VAR% (S-19)
        }

        var path = normalized.Value;
        if (path.IsVolumeRoot
            || (inside is not null && !path.IsSameOrDescendantOf(inside))
            || (requireImageExtension && !IconExtensions.Contains(System.IO.Path.GetExtension(path.Name), StringComparer.OrdinalIgnoreCase)))
        {
            return null;
        }

        // Volume before file system: a network or removable volume is never touched (F-021 FR-2).
        if (environment.GetVolumeForPath(path.Value) is not { Kind: VolumeKind.Fixed })
        {
            return null;
        }

        try
        {
            return fileSystem.GetEntry(path.Value) is { IsDirectory: false } ? path : null;
        }
        catch (SystemIoException)
        {
            return null; // cannot tell: no icon is better than a guess
        }
    }

    /// <summary>"path", "\"path\"", "path,3", "\"path\",-101": the part after the last comma counts as the index only if it is an integer.</summary>
    internal static bool TrySplitDisplayIcon(string value, out string path, out int index)
    {
        path = string.Empty;
        index = 0;
        var text = value.Trim();
        if (text.Length == 0)
        {
            return false;
        }

        string tail;
        if (text[0] == '"')
        {
            var close = text.IndexOf('"', 1);
            if (close < 2)
            {
                return false;
            }

            path = text[1..close];
            tail = text[(close + 1)..].Trim();
            if (tail.StartsWith(',') && int.TryParse(tail.AsSpan(1).Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var quotedIndex))
            {
                index = quotedIndex;
            }
        }
        else
        {
            var comma = text.LastIndexOf(',');
            if (comma >= 0 && int.TryParse(text.AsSpan(comma + 1).Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var plainIndex))
            {
                index = plainIndex;
                text = text[..comma];
            }

            path = text.Trim();
        }

        return path.Length > 0;
    }
}
