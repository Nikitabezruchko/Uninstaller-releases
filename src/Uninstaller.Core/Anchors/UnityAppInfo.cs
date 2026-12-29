using System.Text;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Anchors;

/// <summary>Company and product a Unity game declares: its saves lie in <c>LocalLow\Company\Product</c>.</summary>
internal sealed record UnityDeclaration(string Company, string Product);

/// <summary>
/// P-100: <c>&lt;root&gt;\&lt;name&gt;_Data\app.info</c> of a Unity game — two lines, company and product. The file is UNTRUSTED data:
/// only two plain folder names are accepted, never a path; anything else is no declaration. Read-only.
/// </summary>
internal static class UnityAppInfo
{
    public const string AnchorKind = "UnityAppInfo";

    private const long MaxLength = 4 * 1024;
    private const int MaxNameLength = 100;
    private const char Separator = '|'; // not allowed in a folder name, so it cannot be part of a value

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly char[] Forbidden = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    public static ExtraAnchor ToAnchor(UnityDeclaration declaration, string root) =>
        new(AnchorKind, string.Join(Separator, declaration.Company, declaration.Product, root));

    public static bool TryParse(ExtraAnchor anchor, out UnityDeclaration declaration, out string root)
    {
        var parts = anchor.Kind == AnchorKind ? anchor.Value.Split(Separator, 3) : [];
        declaration = parts.Length == 3 ? new(parts[0], parts[1]) : new(string.Empty, string.Empty);
        root = parts.Length == 3 ? parts[2] : string.Empty;
        return parts.Length == 3;
    }

    /// <summary>The declarations of the data folders directly in <paramref name="root"/>; links are not entered.
    /// <paramref name="claim"/>: the program stays and the declaration only protects, so a name is taken the way it lands on the disk
    /// (forbidden characters replaced, trailing dots dropped) instead of being refused. <paramref name="unreadable"/> — an
    /// <c>app.info</c> could not be read (a broken one is simply no declaration).</summary>
    public static IReadOnlyList<UnityDeclaration> ReadRoot(IFileSystem fileSystem, string root, ILogger log, bool claim, out bool unreadable)
    {
        unreadable = false;
        var result = new List<UnityDeclaration>();
        try
        {
            if (fileSystem.GetEntry(root) is not { IsDirectory: true, IsReparsePoint: false })
            {
                return result;
            }

            foreach (var folder in fileSystem.EnumerateDirectory(root))
            {
                if (folder is { IsDirectory: true, IsReparsePoint: false } && folder.Name.EndsWith("_Data", StringComparison.OrdinalIgnoreCase)
                    && Read(fileSystem, folder.Path + @"\app.info", log, claim, ref unreadable) is { } declaration && !result.Contains(declaration))
                {
                    result.Add(declaration);
                }
            }
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Unity: '{Root}' cannot be listed ({Kind}).", root, e.Kind);
        }

        return result;
    }

    private static UnityDeclaration? Read(IFileSystem fileSystem, string path, ILogger log, bool claim, ref bool unreadable)
    {
        try
        {
            if (fileSystem.GetEntry(path) is not { IsDirectory: false, IsReparsePoint: false, Length: <= MaxLength })
            {
                return null;
            }

            var lines = StrictUtf8.GetString(fileSystem.ReadAllBytes(path)).TrimStart('\uFEFF').TrimEnd('\r', '\n').Split('\n');
            if (lines.Length != 2)
            {
                return null;
            }

            var company = lines[0].TrimEnd('\r');
            var product = lines[1].TrimEnd('\r');
            if (claim)
            {
                (company, product) = (AsOnDisk(company), AsOnDisk(product));
            }

            return IsPlainName(company) && IsPlainName(product) ? new(company, product) : null;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
        catch (SystemIoException e) when (e.Kind != IoErrorKind.NotFound)
        {
            log.LogInformation(e, "Unity: '{Path}' cannot be read ({Kind}).", path, e.Kind);
            unreadable = true;
            return null;
        }
        catch (SystemIoException)
        {
            return null;
        }
    }

    internal static string AsOnDisk(string name) =>
        string.Concat(name.Select(c => Forbidden.Contains(c) || char.IsControl(c) ? '_' : c)).Trim().TrimEnd('.', ' ');

    private static bool IsPlainName(string name) =>
        name.Length is > 0 and <= MaxNameLength && name.IndexOfAny(Forbidden) < 0 && !name.Any(char.IsControl)
        && !char.IsWhiteSpace(name[0]) && !char.IsWhiteSpace(name[^1]) && name[^1] != '.';
}
