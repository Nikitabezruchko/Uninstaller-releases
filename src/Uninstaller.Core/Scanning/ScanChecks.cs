using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Safety;

namespace Uninstaller.Core.Scanning;

/// <summary>Read-only checks shared by the providers that bind a registry value or a file to a program (F-031, F-034): one place, one rule.</summary>
internal static class ScanChecks
{
    /// <summary>F-031 FR-8: an exe is absent on a reachable local volume, without following a link.</summary>
    public static bool CompatibilityExeAbsent(IFileSystem files, ISystemEnvironment environment, NormalizedPath? exe, ILogger log)
    {
        if (exe is null || !exe.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            return VolumePolicy.Resolve(environment, exe.RootValue) is not null && files.GetQuarantineSource(exe.Value) is null;
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Compatibility Layers: absence of {Path} could not be confirmed ({Kind}).", exe, e.Kind);
            return false;
        }
    }

    /// <summary>F-031 FR-5, S-13: the bound path is not a file-system link and no ancestor of it is (the file system never follows one,
    /// so it reports LinkInPath). A missing path passes (the file may be gone after the uninstall); "cannot tell" rejects.</summary>
    public static bool LinkFree(IFileSystem files, NormalizedPath path, ILogger log, string area)
    {
        try
        {
            return files.GetQuarantineSource(path.Value) is not { IsReparsePoint: true };
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Leftovers ({Area}): {Path} is behind a link or cannot be read ({Kind}); skipped.", area, path, e.Kind);
            return false;
        }
    }

    /// <summary>F-035 FR-4, F-034 FR-5: the bound path is not a directory and not a link (nor behind one); a missing path is fine — the
    /// program may be uninstalled already. "Cannot tell" rejects.</summary>
    public static bool TargetUsable(IFileSystem files, NormalizedPath target, ILogger log, string area)
    {
        try
        {
            return files.GetQuarantineSource(target.Value) is not { } entry || (!entry.IsDirectory && !entry.IsReparsePoint);
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Leftovers ({Area}): target {Path} is behind a link or cannot be read ({Kind}); skipped.", area, target, e.Kind);
            return false;
        }
    }

    /// <summary>A shared container: a real key, once per physical key. A System link (WOW64 shared key) is the same physical key
    /// that the other view already lists; a foreign link or an unreadable link state is skipped without entering.</summary>
    public static RegistryPath? Container(IRegistry registry, PathNormalizer normalizer, ILogger log, string area,
        RegistryHive hive, RegistryView view, string subKey, HashSet<RegistryPath> seen)
    {
        var path = normalizer.NormalizeRegistryKey(hive, view, subKey, PathInputKind.Literal);
        if (!path.IsSuccess)
        {
            return null;
        }

        try
        {
            var info = registry.GetKeyInfo(hive, view, subKey);
            if (info is null || info.Link != RegistryLinkKind.None)
            {
                return null;
            }
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "Leftovers ({Area}): link state of {Key} is unknown ({Kind}); skipped.", area, path.Value, e.Kind);
            return null;
        }

        return seen.Add(path.Value) ? path.Value : null;
    }
}
