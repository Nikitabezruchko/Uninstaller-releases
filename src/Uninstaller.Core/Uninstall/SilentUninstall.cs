using System.Text;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Programs.Registry;

namespace Uninstaller.Core.Uninstall;

public enum InstallerFamily { Unknown, InnoSetup, Nsis, InstallShield, Burn }

public sealed record InstallerInfo(InstallerFamily Family, bool QuietAvailable);

internal sealed record InstallerMarkers(RegistryValue? InnoVersion, RegistryValue? BundleCachePath, RegistryValue? BundleVersion);

internal static class SilentUninstall
{
    internal static InstallerFamily Identify(ReadOnlySpan<byte> header, InstallerMarkers markers, bool cacheMatches, out bool conflict)
    {
        // NSIS firstheader follows the executable stub on a sector boundary. Bit 0 marks an uninstaller.
        var nsis = false;
        for (var offset = 512; offset + 28 <= header.Length; offset += 512)
        {
            if ((header[offset] & 1) != 0 && header.Slice(offset + 4, 16).SequenceEqual<byte>(
                [0xef, 0xbe, 0xad, 0xde, .. "NullsoftInst"u8]))
            {
                nsis = true;
                break;
            }
        }

        var inno = Version.TryParse(UninstallValueParser.ReadString(markers.InnoVersion), out _);
        var burn = cacheMatches && UninstallValueParser.ReadString(markers.BundleVersion) is not null;
        var shield = header.IndexOf(Encoding.Unicode.GetBytes("InstallShield Setup Launcher")) >= 0
            || header.IndexOf(Encoding.Unicode.GetBytes("InstallShield® Setup Launcher")) >= 0;
        conflict = (markers.BundleCachePath is not null && !cacheMatches)
            || (nsis ? 1 : 0) + (inno ? 1 : 0) + (burn ? 1 : 0) + (shield ? 1 : 0) > 1;
        if (conflict) return InstallerFamily.Unknown;
        if (nsis) return InstallerFamily.Nsis;
        if (inno) return InstallerFamily.InnoSetup;
        if (burn) return InstallerFamily.Burn;
        return shield ? InstallerFamily.InstallShield : InstallerFamily.Unknown;
    }

    internal static ResolvedUninstallCommand? Select(InstallerFamily family, ResolvedUninstallCommand normal,
        ResolvedUninstallCommand? ready)
    {
        // Only accept mode switches. In particular a shared bootstrapper cannot switch product IDs,
        // DLLs, response files or destinations through QuietUninstallString.
        var args = normal.Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!Compatible(family, args)) return null;

        if (ready is not null && ready.Executable.Equals(normal.Executable, StringComparison.OrdinalIgnoreCase))
        {
            var quiet = ready.Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (Compatible(family, quiet, registered: true) && quiet.Any(x => IsSilent(family, x))
                && args.All(x => quiet.Contains(x, StringComparer.OrdinalIgnoreCase)))
            {
                return normal with { Arguments = ready.Arguments };
            }
        }

        string[] required = family switch
        {
            InstallerFamily.InnoSetup => ["/VERYSILENT", "/NORESTART"],
            InstallerFamily.Nsis => ["/S"],
            InstallerFamily.InstallShield => ["/s"],
            InstallerFamily.Burn => ["/quiet", "/norestart"],
            _ => [],
        };
        if (required.Length == 0) return null;
        var missing = required.Except(args, StringComparer.OrdinalIgnoreCase);
        return normal with { Arguments = string.Join(' ', args.Concat(missing)) };
    }

    private static bool Compatible(InstallerFamily family, string[] args, bool registered = false)
    {
        if (args.Distinct(StringComparer.OrdinalIgnoreCase).Count() != args.Length) return false;
        var upper = args.Select(x => x.ToUpperInvariant()).ToArray();
        return family switch
        {
            InstallerFamily.InnoSetup => upper.All(x => x is "/VERYSILENT" or "/NORESTART" or "/SUPPRESSMSGBOXES" or "/LOG"
                    || registered && x == "/SILENT")
                && upper.Count(x => x is "/SILENT" or "/VERYSILENT") <= 1,
            InstallerFamily.Nsis => args.All(x => x == "/S"),
            InstallerFamily.InstallShield => upper.Contains("-REMOVEONLY")
                && upper.All(x => x is "-REMOVEONLY" or "-RUNFROMTEMP" or "/S"),
            InstallerFamily.Burn => upper.Count(x => x is "/UNINSTALL" or "-UNINSTALL") == 1
                && upper.All(x => x is "/UNINSTALL" or "-UNINSTALL" or "/QUIET" or "/NORESTART"),
            _ => upper.All(x => x is "/S" or "/QUIET" or "/SILENT" or "/VERYSILENT" or "/NORESTART" or "--SILENT")
                && upper.Count(x => x != "/NORESTART") <= 1,
        };
    }

    private static bool IsSilent(InstallerFamily family, string arg) => family switch
    {
        InstallerFamily.InnoSetup => arg.Equals("/VERYSILENT", StringComparison.OrdinalIgnoreCase)
            || arg.Equals("/SILENT", StringComparison.OrdinalIgnoreCase),
        InstallerFamily.Burn => arg.Equals("/quiet", StringComparison.OrdinalIgnoreCase),
        _ => !arg.Equals("/norestart", StringComparison.OrdinalIgnoreCase)
            && (family != InstallerFamily.InstallShield || arg.Equals("/s", StringComparison.OrdinalIgnoreCase)),
    };
}
