using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Programs.Size;

/// <summary>
/// F-020 FR-2/FR-3: which folder to measure for a program, or null (size unknown). A candidate is rejected when it is not a plain,
/// existing, non-link folder on a fixed volume, or when it is a protected/Windows/volume-root path or inside Package Cache (S-03, S-19).
/// The file system is touched only for candidates that passed every path check.
/// </summary>
public sealed class SizeFolderResolver(PathNormalizer normalizer, ISystemEnvironment env, IFileSystem fs)
{
    private const string WindowsApps = "WindowsApps";

    public NormalizedPath? Resolve(ProgramData data, InstallPathSession session)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(session);
        var store = data.InstallerType == InstallerType.Store;
        var cache = PackageCacheFolder();
        foreach (var candidate in Candidates(data))
        {
            if (!IsAllowedByPath(candidate, session, cache, store) || !IsPlainFixedFolder(candidate))
            {
                continue;
            }

            return candidate;
        }

        return null;
    }

    /// <summary>
    /// The program's own folder as far as the text says, with NO file-system or volume checks: other programs' roots to cut out of a size
    /// (ADR-003 p.4). The first candidate that passes the path rules (not protected, not a volume root, not Windows…): a junk
    /// InstallLocation such as the user profile must not hide the real folder found by the executable (R1-4).
    /// </summary>
    public NormalizedPath? NominalRoot(ProgramData data, InstallPathSession session)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(session);
        var store = data.InstallerType == InstallerType.Store;
        var cache = PackageCacheFolder();
        return Candidates(data).FirstOrDefault(c => IsAllowedByPath(c, session, cache, store));
    }

    private IEnumerable<NormalizedPath> Candidates(ProgramData data)
    {
        if (data.InstallLocation is { } location && Normalize(location.Value) is { } folder)
        {
            yield return folder;
        }

        if (data.InstallerType == InstallerType.Store)
        {
            yield break;
        }

        if (data.DisplayIcon is { } icon && UninstallCommand.IconFilePath(icon.Value) is { } iconFile && Normalize(iconFile)?.Parent is { } iconFolder)
        {
            yield return iconFolder;
        }

        if (data.UninstallString is { } uninstall)
        {
            foreach (var executable in UninstallCommand.ExecutableCandidates(uninstall.Value))
            {
                if (Normalize(executable)?.Parent is { } exeFolder)
                {
                    yield return exeFolder;
                }
            }
        }
    }

    private NormalizedPath? Normalize(string text)
    {
        var result = normalizer.Normalize(text, PathInputKind.Text);
        return result.IsSuccess ? result.Value : null; // empty, unexpanded %VAR%, relative: S-19
    }

    private NormalizedPath? PackageCacheFolder()
    {
        var programData = env.GetKnownFolder(KnownFolder.ProgramData);
        return programData is null ? null : normalizer.Normalize(programData.TrimEnd('\\') + @"\Package Cache", PathInputKind.Literal).Value;
    }

    private bool IsAllowedByPath(NormalizedPath path, InstallPathSession session, NormalizedPath? packageCache, bool store)
    {
        if (!(store && IsStoreAppFolder(path)) && !session.IsJudgeable(path))
        {
            return false;
        }

        return packageCache is null || !path.IsSameOrDescendantOf(packageCache);
    }

    /// <summary>A direct child of WindowsApps that lies in a volume root or in Program Files (WindowsApps itself is not allowed).</summary>
    private bool IsStoreAppFolder(NormalizedPath path)
    {
        if (path.Parent is not { } parent || !parent.Name.Equals(WindowsApps, StringComparison.OrdinalIgnoreCase) || parent.Parent is not { } grand)
        {
            return false;
        }

        if (grand.IsVolumeRoot)
        {
            return true;
        }

        var programFiles = env.GetKnownFolder(KnownFolder.ProgramFiles);
        return programFiles is not null && normalizer.Normalize(programFiles, PathInputKind.Literal).Value is { } pf && pf.Equals(grand);
    }

    private bool IsPlainFixedFolder(NormalizedPath path)
    {
        var volume = env.GetVolumeForPath(path.Value);
        if (volume is null || volume.Kind != VolumeKind.Fixed)
        {
            return false; // removable, network, unplugged: never touched
        }

        try
        {
            return fs.GetEntry(path.Value) is { IsDirectory: true, IsReparsePoint: false };
        }
        catch (SystemIoException)
        {
            return false;
        }
    }
}
