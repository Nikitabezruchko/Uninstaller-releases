using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Programs.Inspect;

/// <param name="SignatureChecked">False when no executable of the program was found, so nothing can be said about a signature.</param>
/// <param name="Signer">Who signed the main executable; null when it has no valid embedded signature.</param>
/// <param name="LastUsedUtc">The last start Windows or Steam remembers; null when neither does.</param>
public sealed record ProgramInsight(bool SignatureChecked, string? Signer, DateTimeOffset? LastUsedUtc);

public interface IProgramInsights
{
    /// <summary>Synchronous: call from a background thread.</summary>
    ProgramInsight Read(ProgramData data);
}

/// <summary>
/// What helps to decide whether a program is still needed: who signed it and when it was last started. Display only: nothing here
/// affects what a removal may touch. Sources of the date: UserAssist of the current user (starts from Explorer and the Start menu)
/// and LastPlayed of the Steam manifest.
/// </summary>
public sealed partial class ProgramInsights(
    IRegistry registry, IFileSystem files, ISystemEnvironment environment, PathNormalizer normalizer, IFileSignatureReader signatures,
    ILogger<ProgramInsights> logger) : IProgramInsights
{
    private const string UserAssist = @"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist";

    // The two lists of Windows 7 and later: executables and shortcuts.
    private static readonly string[] Lists = ["{CEBFF5CD-ACE2-4F4F-9178-9926F41749EA}", "{F4E57C4B-2036-45F0-A9AB-443BCFE33D9F}"];

    // UserAssist writes the start of a path as the GUID of a known folder.
    private static readonly (string Id, KnownFolder Folder, string Below)[] Folders =
    [
        ("{6D809377-6AF0-444B-8957-A3773F02200E}", KnownFolder.ProgramFiles, ""),
        ("{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}", KnownFolder.ProgramFilesX86, ""),
        ("{F38BF404-1D43-42F2-9305-67DE0B28FC23}", KnownFolder.Windows, ""),
        ("{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}", KnownFolder.Windows, @"\System32"),
    ];

    private static readonly string[] NotTheProgram = ["unins", "uninst", "setup", "install", "update", "crash"];

    public ProgramInsight Read(ProgramData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var folder = OwnFolder(data.InstallLocation?.Value);
        var icon = IconExecutable(data.DisplayIcon?.Value);
        var exe = icon ?? (folder is null ? null : FirstExecutable(folder));
        var signer = exe is null ? null : signatures.SignerOf(exe);
        var lastUsed = Later(FromUserAssist(folder, icon), FromSteam(data.KeyName, folder));
        return new ProgramInsight(exe is not null, signer, lastUsed);
    }

    /// <summary>The install folder when it is the program's own: a shared one would date the program by its neighbours.</summary>
    private string? OwnFolder(string? text)
    {
        if (Local(text) is not { } path || path.Count(c => c == '\\') < 2 && path.EndsWith('\\'))
        {
            return null;
        }

        KnownFolder[] shared =
        [
            KnownFolder.Windows, KnownFolder.ProgramFiles, KnownFolder.ProgramFilesX86, KnownFolder.ProgramData,
            KnownFolder.UserProfile, KnownFolder.LocalAppData, KnownFolder.RoamingAppData,
        ];
        return shared.Any(f => string.Equals(environment.GetKnownFolder(f), path, StringComparison.OrdinalIgnoreCase)) ? null : path;
    }

    /// <summary>A normalized path on a fixed volume, or null (S-19; a network path is never touched).</summary>
    private string? Local(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var normalized = normalizer.Normalize(text, PathInputKind.Text);
        return normalized.IsSuccess && environment.GetVolumeForPath(normalized.Value.Value) is { Kind: VolumeKind.Fixed }
            ? normalized.Value.Value
            : null;
    }

    private string? IconExecutable(string? icon)
    {
        if (icon is null)
        {
            return null;
        }

        var text = IconIndex().Replace(icon.Trim(), string.Empty).Trim('"');
        return text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !IsHelper(text) && Local(text) is { } path && Exists(path)
            ? path
            : null;
    }

    private string? FirstExecutable(string folder)
    {
        try
        {
            return files.EnumerateDirectory(folder)
                .Where(e => !e.IsDirectory && e.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !IsHelper(e.Path))
                .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .Select(e => e.Path)
                .FirstOrDefault();
        }
        catch (SystemIoException e)
        {
            logger.LogDebug(e, "Insights: {Folder} could not be read.", folder);
            return null;
        }
    }

    private static bool IsHelper(string path)
    {
        var name = path[(path.LastIndexOf('\\') + 1)..];
        return NotTheProgram.Any(word => name.StartsWith(word, StringComparison.OrdinalIgnoreCase));
    }

    private bool Exists(string path)
    {
        try
        {
            return files.GetEntry(path) is { IsDirectory: false };
        }
        catch (SystemIoException)
        {
            return false;
        }
    }

    private DateTimeOffset? FromUserAssist(string? folder, string? exe)
    {
        if (folder is null && exe is null)
        {
            return null;
        }

        DateTimeOffset? latest = null;
        try
        {
            foreach (var list in Lists)
            {
                var key = $@"{UserAssist}\{list}\Count";
                if (!registry.KeyExists(RegistryHive.CurrentUser, RegistryView.Registry64, key))
                {
                    continue;
                }

                foreach (var name in registry.GetValueNames(RegistryHive.CurrentUser, RegistryView.Registry64, key))
                {
                    var path = Expand(Rot13(name));
                    var own = string.Equals(path, exe, StringComparison.OrdinalIgnoreCase)
                        || (folder is not null && path.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase) && !IsHelper(path));
                    // 72 bytes; the FILETIME of the last start is at offset 60.
                    if (own && registry.GetValueBytes(RegistryHive.CurrentUser, RegistryView.Registry64, key, name) is { Data.Length: >= 68 } value)
                    {
                        var time = BitConverter.ToInt64([.. value.Data], 60);
                        if (time > 0 && time < DateTime.MaxValue.ToFileTimeUtc())
                        {
                            latest = Later(latest, DateTimeOffset.FromFileTime(time).ToUniversalTime());
                        }
                    }
                }
            }
        }
        catch (SystemIoException e)
        {
            logger.LogDebug(e, "Insights: UserAssist could not be read.");
        }

        return latest;
    }

    private string Expand(string path)
    {
        foreach (var (id, known, below) in Folders)
        {
            if (path.StartsWith(id, StringComparison.OrdinalIgnoreCase) && environment.GetKnownFolder(known) is { } root)
            {
                return root + below + path[id.Length..];
            }
        }

        return path;
    }

    private static string Rot13(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            result.Append(c switch
            {
                >= 'a' and <= 'z' => (char)('a' + ((c - 'a' + 13) % 26)),
                >= 'A' and <= 'Z' => (char)('A' + ((c - 'A' + 13) % 26)),
                _ => c,
            });
        }

        return result.ToString();
    }

    private DateTimeOffset? FromSteam(string? keyName, string? folder)
    {
        const string common = @"\steamapps\common\";
        var id = keyName is null ? Match.Empty : SteamKey().Match(keyName);
        var at = folder?.IndexOf(common, StringComparison.OrdinalIgnoreCase) ?? -1;
        if (!id.Success || at < 0)
        {
            return null;
        }

        try
        {
            var manifest = Encoding.UTF8.GetString(files.ReadAllBytes($@"{folder![..at]}\steamapps\appmanifest_{id.Groups[1].Value}.acf"));
            var played = LastPlayed().Match(manifest);
            return played.Success && long.TryParse(played.Groups[1].Value, CultureInfo.InvariantCulture, out var seconds)
                && seconds is > 0 and < 253_402_300_799
                    ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                    : null;
        }
        catch (SystemIoException e)
        {
            logger.LogDebug(e, "Insights: the Steam manifest could not be read.");
            return null;
        }
    }

    private static DateTimeOffset? Later(DateTimeOffset? a, DateTimeOffset? b) => a is null || b > a ? b ?? a : a;

    [GeneratedRegex(@",\s*-?\d+$")]
    private static partial Regex IconIndex();

    [GeneratedRegex(@"^Steam App ([0-9]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SteamKey();

    [GeneratedRegex("\"LastPlayed\"\\s+\"([0-9]+)\"")]
    private static partial Regex LastPlayed();
}
