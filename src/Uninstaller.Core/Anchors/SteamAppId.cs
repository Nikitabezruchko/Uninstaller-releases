using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Anchors;

/// <summary>
/// F-072 FR-1: reading and parsing of <c>steam_appid.txt</c> and the format of the anchor "SteamAppId" ("{AppID};{root folder}").
/// Read-only; one file at a time, at most <see cref="MaxBytes"/> bytes. Stateless, thread-safe.
/// </summary>
public static class SteamAppId
{
    public const string AnchorKind = "SteamAppId";
    public const string FileName = "steam_appid.txt";
    public const string SettingsFolder = "steam_settings";
    public const int MaxBytes = 32;

    /// <summary>F-072 FR-4: the shared test AppID (Spacewar) says nothing about a game.</summary>
    public const int Spacewar = 480;

    private static readonly byte[] Bom = [0xEF, 0xBB, 0xBF];

    /// <summary>The content: after trimming only a decimal integer 1..2 147 483 647.</summary>
    public static bool TryParse(ReadOnlySpan<byte> content, out int appId)
    {
        appId = 0;
        if (content.Length > MaxBytes)
        {
            return false;
        }

        if (content.StartsWith(Bom))
        {
            content = content[3..];
        }

        var text = System.Text.Encoding.UTF8.GetString(content).Trim();
        return text.Length is >= 1 and <= 10
            && text.All(c => c is >= '0' and <= '9')
            && long.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value)
            && value is >= 1 and <= int.MaxValue
            && (appId = (int)value) > 0;
    }

    /// <summary>The AppID of "folder\steam_appid.txt", or null (no file, a link, too big, not a number, cannot be read — logged).</summary>
    public static int? ReadFile(IFileSystem fileSystem, string folder, ILogger log)
    {
        var path = folder.TrimEnd('\\') + @"\" + FileName;
        try
        {
            if (fileSystem.GetEntry(path) is not { } entry)
            {
                return null;
            }

            if (entry.IsDirectory || entry.IsReparsePoint || entry.Length > MaxBytes)
            {
                log.LogInformation("Steam AppID: '{Path}' is not a small regular file; no anchor.", path);
                return null;
            }

            if (TryParse(fileSystem.ReadAllBytes(path), out var id))
            {
                return id;
            }

            log.LogInformation("Steam AppID: '{Path}' does not hold a valid AppID; no anchor.", path);
            return null;
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Steam AppID: '{Path}' cannot be read ({Kind}); no anchor.", path, e.Kind);
            return null;
        }
    }

    /// <summary>FR-1: the file in the root and in "steam_settings"; two different valid values — no anchor (conservative).</summary>
    public static int? ReadRoot(IFileSystem fileSystem, string root, ILogger log)
    {
        var ids = new List<int>();
        if (ReadFile(fileSystem, root, log) is { } direct)
        {
            ids.Add(direct);
        }

        var settings = root.TrimEnd('\\') + @"\" + SettingsFolder;
        try
        {
            if (fileSystem.GetEntry(settings) is { IsDirectory: true, IsReparsePoint: false } && ReadFile(fileSystem, settings, log) is { } inner)
            {
                ids.Add(inner);
            }
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Steam AppID: '{Path}' cannot be examined ({Kind}).", settings, e.Kind);
        }

        var distinct = ids.Distinct().ToList();
        if (distinct.Count > 1)
        {
            log.LogInformation("Steam AppID: '{Root}' holds different AppIDs; no anchor.", root);
        }

        return distinct.Count == 1 ? distinct[0] : null;
    }

    public static string FormatAnchor(int appId, string root) => $"{appId};{root}";

    public static bool TryParseAnchor(ExtraAnchor anchor, out int appId, out string root)
    {
        appId = 0;
        root = "";
        if (anchor.Kind != AnchorKind || anchor.Value.IndexOf(';') is not (> 0 and var cut)
            || !int.TryParse(anchor.Value.AsSpan(0, cut), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out appId)
            || appId < 1)
        {
            return false;
        }

        root = anchor.Value[(cut + 1)..];
        return root.Length > 0;
    }
}
