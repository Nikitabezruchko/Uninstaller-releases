namespace Uninstaller.Core.Programs;

/// <summary>
/// F-017 FR-8 data for "system" programs (S-15). The lists grow without touching the classifier's logic. The patterns are wide
/// on purpose: a wrong "system" only means that leftover search is not offered (safe).
/// </summary>
internal static class SystemProgramRules
{
    public static IReadOnlyList<string> ReleaseTypes { get; } = ["Security Update", "Update", "Hotfix", "Update Rollup", "Service Pack"];

    /// <summary>DisplayName patterns with '*' (whole name, ignore case).</summary>
    public static IReadOnlyList<string> NamePatterns { get; } =
    [
        "Microsoft Visual C++ * Redistributable*",
        "Microsoft Visual C++ * Runtime*",
        "Microsoft .NET*", // Runtime, Framework, Host, SDK, Toolset, Targeting Pack, Workload, ".NET Core" (S-15)
        "Microsoft ASP.NET Core*",
        "Microsoft Windows Desktop*",
        "Microsoft DirectX*",
        "DirectX*Runtime*",
        "Microsoft Edge WebView2 Runtime*",

        // Other shared Microsoft runtimes (P-07 safety O-6): leftover search would hit files other programs rely on.
        "Microsoft Visual Studio * Tools for Office Runtime*", // VSTO Runtime
        "Microsoft Visual Studio Tools for Applications*",
        "Microsoft Update Health Tools*",
        "Microsoft GameInput*",
        "Windows Software Development Kit*",
        "Windows SDK*",
        "Microsoft Windows App Runtime*",
        "Windows App Runtime*",
    ];

    /// <summary>DisplayName prefixes (ignore case).</summary>
    public static IReadOnlyList<string> NamePrefixes { get; } = ["Windows Driver Package"];

    /// <summary>F-091: ids of packages with runtimes ("*" as above): their names are not those of the installers.</summary>
    public static IReadOnlyList<string> PackagePatterns { get; } =
    [
        "vcredist*", "vcruntime*", "vclibs*", "*-vclibs*", "dotnet*", "netfx*", "aspnetcore*", "windowsdesktop-runtime*", "webview2*", "*-webview2*",
        "directx*", "windows-sdk*", "windows-app-runtime*", "windowsappruntime*", "vstor*", "kb*",
    ];

    /// <param name="packageId">The id without the prefix of the manager.</param>
    public static bool IsSystemPackage(string packageId) => PackagePatterns.Any(p => WildcardMatcher.IsMatch(p, packageId));

    public static bool IsSystem(ProgramData data)
    {
        if (data.ReleaseType is { } release && ReleaseTypes.Any(r => r.Equals(release, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (ContainsKbId(data.KeyName) || ContainsKbId(data.DisplayName))
        {
            return true;
        }

        if (data.DisplayName is not { } name)
        {
            return false;
        }

        return NamePrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase))
            || NamePatterns.Any(p => WildcardMatcher.IsMatch(p, name));
    }

    /// <summary>"KB" + 6 or 7 digits, on word boundaries (hand-written scanner).</summary>
    internal static bool ContainsKbId(string? text)
    {
        if (text is null)
        {
            return false;
        }

        for (var i = text.IndexOf("KB", StringComparison.OrdinalIgnoreCase); i >= 0; i = text.IndexOf("KB", i + 1, StringComparison.OrdinalIgnoreCase))
        {
            if (i > 0 && char.IsLetterOrDigit(text[i - 1]))
            {
                continue;
            }

            var end = i + 2;
            while (end < text.Length && text[end] is >= '0' and <= '9')
            {
                end++;
            }

            var digits = end - (i + 2);
            if (digits is 6 or 7 && (end == text.Length || !char.IsLetterOrDigit(text[end])))
            {
                return true;
            }
        }

        return false;
    }
}
