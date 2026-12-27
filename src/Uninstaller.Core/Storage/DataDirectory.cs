using System.Globalization;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Storage;

/// <summary>
/// The protected data directory "&lt;ProgramData&gt;\Uninstaller" (ADR-005 p.1, p.6; F-004 FR-2, FR-3) shared by settings,
/// the journal and the diagnostic log. A directory somebody else created beforehand is hostile: its ACL is not rewritten and
/// nothing inside is read — it is moved aside and a new one is created with the protected ACL from the first moment.
/// </summary>
public sealed class DataDirectory
{
    /// <summary>Name of the data directory under ProgramData — the one source for DataDirectory and SafetyGuard (S-03).</summary>
    public const string FolderName = "Uninstaller";

    /// <summary>Marker file of our own data directory (ADR-005 p.7): written at creation; only its presence counts.</summary>
    public const string MarkerFileName = ".uninstaller-data";

    private const string AdministratorsSid = "S-1-5-32-544";
    private const string SystemSid = "S-1-5-18";
    private const string SettingsFileName = "settings.json";
    private const int MaxAttempts = 3;
    private const int MaxAsideSuffix = 100;

    private readonly IFileSystem _files;
    private readonly ISystemEnvironment _environment;
    private readonly TimeProvider _time;
    private readonly ILogger<DataDirectory> _logger;
    private readonly Lock _gate = new();
    private string? _rootPath;
    private bool _prepared;

    public DataDirectory(IFileSystem files, ISystemEnvironment environment, TimeProvider time, ILogger<DataDirectory> logger)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _files = files;
        _environment = environment;
        _time = time;
        _logger = logger;
    }

    /// <summary>"&lt;ProgramData&gt;\Uninstaller". Computed on first use (no I/O in the constructor).</summary>
    /// <exception cref="SystemIoException">Other — ProgramData cannot be determined.</exception>
    public string RootPath
    {
        get
        {
            if (_rootPath is { } cached)
            {
                return cached;
            }

            var programData = _environment.GetKnownFolder(KnownFolder.ProgramData)
                ?? throw new SystemIoException(IoErrorKind.Other, "ProgramData", "The ProgramData folder cannot be determined.");
            _rootPath = Join(programData, FolderName);
            return _rootPath;
        }
    }

    /// <summary>
    /// Makes the directory usable: created protected, or an existing trusted one brought to the protected ACL, or a hostile one
    /// moved aside and replaced. Synchronous, thread-safe. False — do not read or write anything inside (the reason is logged
    /// as an error). Success is cached; a later call only checks that the root is still a plain directory.
    /// </summary>
    public bool TryPrepare()
    {
        lock (_gate)
        {
            string root;
            try
            {
                root = RootPath;
            }
            catch (SystemIoException e)
            {
                _logger.LogError(e, "Data directory is unusable: {Reason}", e.Message);
                return false;
            }

            try
            {
                if (_prepared)
                {
                    if (_files.GetEntry(root) is { IsDirectory: true, IsReparsePoint: false })
                    {
                        return true;
                    }

                    _prepared = false;
                }

                _prepared = Prepare(root);
                return _prepared;
            }
            catch (Exception e) when (e is SystemIoException or ArgumentException)
            {
                _logger.LogError(e, "Data directory {Path} is unusable: {Reason}", root, e.Message);
                return false;
            }
        }
    }

    private bool Prepare(string root)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            // 1. Missing: create it with the protected ACL from the first moment.
            var entry = _files.GetEntry(root);
            if (entry is null)
            {
                try
                {
                    _files.CreateNewProtectedDirectory(root, grantUsersRead: true);
                    _files.WriteAllBytesAtomic(Join(root, MarkerFileName), ReadOnlyMemory<byte>.Empty);
                    return true;
                }
                catch (SystemIoException e) when (e.Kind == IoErrorKind.AlreadyExists)
                {
                    // Somebody created it meanwhile: examine what is there now.
                    entry = _files.GetEntry(root);
                    if (entry is null)
                    {
                        continue;
                    }
                }
            }

            // 2. A link or a file in its place, or a linked settings file: never used and never changed (FR-3).
            if (entry.IsReparsePoint || !entry.IsDirectory)
            {
                _logger.LogError("Data directory {Path} is a link or a file; it is not used and not changed.", root);
                return false;
            }

            if (_files.GetEntry(Join(root, SettingsFileName)) is { IsReparsePoint: true })
            {
                _logger.LogError("Settings file in {Path} is a link; the data directory is not used and not changed.", root);
                return false;
            }

            // 3–5. Trusted owner, and if others may write into it — nothing inside planted by them.
            var security = _files.GetEntrySecurity(root);
            if (security is null)
            {
                continue;
            }

            var hostile = !IsTrusted(security.OwnerSid);
            if (!hostile && !EnsureMarker(root, security))
            {
                return false;
            }

            if (!hostile && !security.OnlyAdministratorsCanWrite)
            {
                if (HasForeignContent(root) is not { } foreign)
                {
                    return false;
                }

                hostile = foreign;
            }

            if (hostile)
            {
                // 6. Moved aside untouched (no ACL applied, nothing read), then created anew.
                var aside = AsideName(root);
                _files.Move(root, aside);
                _logger.LogWarning("Data directory {Path} was not created by an administrator; moved aside to {Aside}.", root, aside);
                continue;
            }

            // 7. Trusted: bring the ACL (with the contents) to the protected one (FR-2, AC-4).
            _files.CreateProtectedDirectory(root, grantUsersRead: true);
            return true;
        }

        _logger.LogError("Data directory {Path} keeps changing; it is not used.", root);
        return false;
    }

    /// <summary>
    /// ADR-005 p.7: a directory with a trusted owner is ours if it has the marker (only its presence counts, any case of the name).
    /// Without the marker it is ours only when empty or when its ACL is exactly ours (a directory created before the marker
    /// existed) — then the marker is added. Otherwise it is foreign: nothing is changed or moved, false (logged).
    /// </summary>
    private bool EnsureMarker(string root, EntrySecurity security)
    {
        var children = _files.EnumerateDirectory(root);
        if (children.Any(c => c.Name.Equals(MarkerFileName, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (children.Count > 0 && !(security.OnlyAdministratorsCanWrite && security.DaclProtected))
        {
            _logger.LogError("Data directory {Path} was not created by Uninstaller (no marker, foreign content); it is not used and not changed.", root);
            return false;
        }

        _files.WriteAllBytesAtomic(Join(root, MarkerFileName), ReadOnlyMemory<byte>.Empty);
        return true;
    }

    /// <summary>True — a link, a foreign owner or a hard link inside; null — the contents cannot be listed (logged).</summary>
    private bool? HasForeignContent(string root)
    {
        foreach (var descendant in _files.EnumerateRecursive(root))
        {
            if (descendant.ContentError is { } error)
            {
                _logger.LogError("Data directory {Path} cannot be checked: {Error} at {Entry}.", root, error, descendant.Path);
                return null;
            }

            if (descendant.IsReparsePoint)
            {
                return true;
            }

            var security = _files.GetEntrySecurity(descendant.Path);
            if (security is not null && (!IsTrusted(security.OwnerSid) || security.HardLinkCount > 1))
            {
                return true;
            }
        }

        return false;
    }

    private string AsideName(string root)
    {
        var stamp = _time.GetUtcNow().UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var name = $"{root}.untrusted-{stamp}";
        for (var suffix = 2; _files.Exists(name); suffix++)
        {
            if (suffix > MaxAsideSuffix)
            {
                throw new SystemIoException(IoErrorKind.AlreadyExists, name, "No free name to move the data directory aside.");
            }

            name = $"{root}.untrusted-{stamp}-{suffix}";
        }

        return name;
    }

    private static bool IsTrusted(string ownerSid) => ownerSid is SystemSid or AdministratorsSid;

    private static string Join(string directory, string name) =>
        directory.EndsWith('\\') ? directory + name : directory + "\\" + name;
}
