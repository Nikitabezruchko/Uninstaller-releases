using System.Globalization;
using System.Text.RegularExpressions;

namespace Uninstaller.Platform.Icons;

/// <summary>Picks the PNG of a Store logo that fits best: "Logo.png" has siblings "Logo.scale-200.png" and "Logo.targetsize-48.png" (F-021 FR-1, FR-6).</summary>
internal static partial class LogoVariants
{
    /// <summary>The logo of a 100 % scale is about 44 px for a list icon; scale-N is compared with pixelSize on that basis.</summary>
    private const double BaseLogoSize = 44;

    /// <summary>The path of the best file among <paramref name="path"/> and its variants in the same folder; null when nothing is there.</summary>
    public static string? Choose(string path, int pixelSize, IReadOnlyList<string> siblingNames)
    {
        var separator = path.LastIndexOf('\\');
        var folder = separator >= 0 ? path[..separator] : string.Empty;
        var file = path[(separator + 1)..];
        var dot = file.LastIndexOf('.');
        var stem = dot > 0 ? file[..dot] : file;
        var extension = dot > 0 ? file[dot..] : string.Empty;

        string? best = null;
        double bestSize = 0;
        var bestFits = false;
        foreach (var name in siblingNames)
        {
            if (name.Length <= stem.Length + 1 + extension.Length || !name.EndsWith(extension, StringComparison.OrdinalIgnoreCase) || !name.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var middle = name[(stem.Length + 1)..^extension.Length];
            var match = VariantPattern().Match(middle);
            if (!match.Success)
            {
                continue;
            }

            var number = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            var size = match.Groups[1].Value.Equals("scale", StringComparison.OrdinalIgnoreCase) ? BaseLogoSize * number / 100 : number;
            var fits = size >= pixelSize;
            if (best is null || (fits != bestFits ? fits : fits ? size < bestSize : size > bestSize))
            {
                best = name;
                bestSize = size;
                bestFits = fits;
            }
        }

        if (best is not null)
        {
            return folder + "\\" + best;
        }

        return siblingNames.Contains(file, StringComparer.OrdinalIgnoreCase) ? path : null;
    }

    [GeneratedRegex(@"^(scale|targetsize)-(\d{1,4})(?:_.*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VariantPattern();
}
