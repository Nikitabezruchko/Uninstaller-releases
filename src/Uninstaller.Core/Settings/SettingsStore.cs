using System.Globalization;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Storage;

namespace Uninstaller.Core.Settings;

/// <summary>
/// settings.json in the protected data directory (F-004, ADR-005 p.3). Load and save run off the calling thread under one
/// semaphore; <see cref="Current"/> is a snapshot read without I/O or locks.
/// </summary>
public sealed class SettingsStore : ISettingsStore, IDisposable
{
    private const string FileName = "settings.json";
    private const string FallbackSystemDriveRoot = @"C:\";
    private const int MaxBadSuffix = 100;

    private readonly IFileSystem _files;
    private readonly ISystemEnvironment _environment;
    private readonly DataDirectory _dataDirectory;
    private readonly TimeProvider _time;
    private readonly ILogger<SettingsStore> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile AppSettings? _current;

    /// <summary>
    /// The state of the file is known (it was read, is missing, or was renamed as unreadable). False after a load that could
    /// not read it (unusable data directory, Busy, AccessDenied): the next save re-reads it first, so saving the in-memory
    /// defaults never shortens the previous folders stored on disk (FR-10).
    /// </summary>
    private bool _fileStateKnown;

    public SettingsStore(
        IFileSystem files, ISystemEnvironment environment, DataDirectory dataDirectory, TimeProvider time, ILogger<SettingsStore> logger)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(dataDirectory);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _files = files;
        _environment = environment;
        _dataDirectory = dataDirectory;
        _time = time;
        _logger = logger;
    }

    public event EventHandler<SettingsChangedEventArgs>? Changed;

    public AppSettings Current =>
        _current ?? throw new InvalidOperationException("Settings are not loaded yet: call LoadAsync first.");

    public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) =>
        Task.Run(
            async () =>
            {
                await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    return LoadCore();
                }
                finally
                {
                    _gate.Release();
                }
            },
            cancellationToken);

    public Task<SettingsSaveResult> SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Validate(settings);
        if (_current is null)
        {
            throw new InvalidOperationException("Settings are not loaded yet: call LoadAsync first.");
        }

        return Task.Run(
            async () =>
            {
                await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    // Nothing is cancelled once the save has started.
                    return SaveCore(settings);
                }
                finally
                {
                    _gate.Release();
                }
            },
            cancellationToken);
    }

    public Task<SettingsSaveResult> UpdateAsync(Func<AppSettings, AppSettings> change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (_current is null)
        {
            throw new InvalidOperationException("Settings are not loaded yet: call LoadAsync first.");
        }

        return Task.Run(
            async () =>
            {
                await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    // A background change must never write in-memory defaults over a file that could not be read.
                    if (!_fileStateKnown)
                    {
                        _logger.LogWarning("Settings: the file could not be read; the change is not saved.");
                        return SettingsSaveResult.WriteFailed;
                    }

                    var changed = change(_current!);
                    Validate(changed);
                    return SaveCore(changed);
                }
                finally
                {
                    _gate.Release();
                }
            },
            cancellationToken);
    }

    public void Dispose() => _gate.Dispose();

    private AppSettings LoadCore()
    {
        var systemDriveRoot = SystemDriveRoot();
        var defaults = CreateDefaults(systemDriveRoot);
        var loaded = defaults;
        _fileStateKnown = false;

        if (!_dataDirectory.TryPrepare())
        {
            _logger.LogError("Settings: the data directory is unusable; defaults are used in memory.");
        }
        else
        {
            var path = SettingsPath();
            switch (TryRead(path, defaults, systemDriveRoot, out var read))
            {
                case ReadOutcome.Missing:
                    _fileStateKnown = true;
                    break;
                case ReadOutcome.Read:
                    loaded = read!;
                    _fileStateKnown = true;
                    break;
                case ReadOutcome.Unreadable:
                    _fileStateKnown = TryRenameBad(path);
                    break;
                default:
                    break;
            }
        }

        // A repeated load never shortens the previous folders already known in memory (S-03, FR-10), whatever it could read.
        if (_current is { } earlier)
        {
            var formers = new List<string>(loaded.PreviousQuarantineFolders);
            AddAll(formers, earlier.PreviousQuarantineFolders);
            Add(formers, earlier.QuarantineFolder, unless: loaded.QuarantineFolder);
            loaded = loaded with { PreviousQuarantineFolders = new PathList(formers) };
        }

        _current = loaded;
        return loaded;
    }

    private SettingsSaveResult SaveCore(AppSettings settings)
    {
        var systemDriveRoot = SystemDriveRoot();
        if (!QuarantineFolderRules.TryNormalizeCurrent(settings.QuarantineFolder, systemDriveRoot, out var folder))
        {
            _logger.LogWarning("Settings: quarantine folder {Folder} is not an absolute path on the system volume; not saved.", settings.QuarantineFolder);
            return SettingsSaveResult.InvalidQuarantineFolder;
        }

        if (!_dataDirectory.TryPrepare())
        {
            _logger.LogError("Settings: the data directory is unusable; not saved.");
            return SettingsSaveResult.DataDirectoryUnusable;
        }

        var previous = _current!;
        var path = SettingsPath();
        var formers = new List<string>();
        if (!_fileStateKnown)
        {
            // The last load could not read the file: what is on disk must not be lost (FR-10).
            switch (TryRead(path, CreateDefaults(systemDriveRoot), systemDriveRoot, out var onDisk))
            {
                case ReadOutcome.Read:
                    AddAll(formers, onDisk!.PreviousQuarantineFolders);
                    Add(formers, onDisk.QuarantineFolder, unless: folder);
                    break;
                case ReadOutcome.Missing:
                    break;
                case ReadOutcome.Unreadable:
                    if (!TryRenameBad(path))
                    {
                        return SettingsSaveResult.WriteFailed;
                    }

                    break;
                default:
                    return SettingsSaveResult.WriteFailed;
            }
        }

        AddAll(formers, previous.PreviousQuarantineFolders);
        foreach (var passed in settings.PreviousQuarantineFolders)
        {
            if (QuarantineFolderRules.TryNormalizeFormer(passed, out var former))
            {
                Add(formers, former);
            }
        }

        Add(formers, previous.QuarantineFolder, unless: folder);
        var saved = settings with { QuarantineFolder = folder, PreviousQuarantineFolders = new PathList(formers) };

        try
        {
            _files.WriteAllBytesAtomic(path, SettingsSerializer.Write(saved));
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.WrongEntryType)
        {
            // The ".tmp" next to the file is a link or has several hard links (planted): never written through, not deleted.
            _logger.LogError(
                e, "Settings: {Path}.tmp (or the file itself) is a link or has several hard links; not written, not deleted.", path);
            return SettingsSaveResult.TempFileBlocked;
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            _logger.LogError(e, "Settings: cannot write {Path}: {Reason}", path, e.Message);
            return SettingsSaveResult.WriteFailed;
        }

        _fileStateKnown = true;
        _current = saved;
        RaiseChanged(previous, saved);
        return SettingsSaveResult.Saved;
    }

    private ReadOutcome TryRead(string path, AppSettings defaults, string systemDriveRoot, out AppSettings? settings)
    {
        settings = null;
        byte[] content;
        try
        {
            content = _files.ReadAllBytes(path);
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
        {
            return ReadOutcome.Missing;
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            // Busy, AccessDenied, a directory in its place...: not damaged, so never renamed.
            _logger.LogError(e, "Settings: cannot read {Path}: {Reason}; defaults are used in memory.", path, e.Message);
            return ReadOutcome.Failed;
        }

        settings = SettingsSerializer.Read(content, defaults, systemDriveRoot, _logger);
        return settings is null ? ReadOutcome.Unreadable : ReadOutcome.Read;
    }

    /// <summary>FR-5: the unreadable file becomes "settings.json.bad-&lt;UTC time&gt;"; a new one is written only by a save.</summary>
    private bool TryRenameBad(string path)
    {
        try
        {
            var stamp = _time.GetUtcNow().UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var target = $"{path}.bad-{stamp}";
            for (var suffix = 2; _files.Exists(target); suffix++)
            {
                if (suffix > MaxBadSuffix)
                {
                    throw new SystemIoException(IoErrorKind.AlreadyExists, target, "No free name for the damaged settings file.");
                }

                target = $"{path}.bad-{stamp}-{suffix}";
            }

            _files.Move(path, target);
            _logger.LogError("Settings: {Path} is damaged; renamed to {Target}, defaults are used.", path, target);
            return true;
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            _logger.LogError(e, "Settings: {Path} is damaged and cannot be renamed: {Reason}", path, e.Message);
            return false;
        }
    }

    private void RaiseChanged(AppSettings previous, AppSettings current)
    {
        var handlers = Changed;
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList().Cast<EventHandler<SettingsChangedEventArgs>>())
        {
            try
            {
                handler(this, new SettingsChangedEventArgs(previous, current));
            }
#pragma warning disable CA1031 // A failing subscriber must not fail the save that already happened (design §3).
            catch (Exception e)
#pragma warning restore CA1031
            {
                _logger.LogError(e, "Settings: a subscriber of Changed failed.");
            }
        }
    }

    private AppSettings CreateDefaults(string systemDriveRoot)
    {
        string uiCulture;
        try
        {
            uiCulture = _environment.UiCultureName;
        }
        catch (SystemIoException e)
        {
            _logger.LogWarning(e, "Settings: the Windows UI language cannot be determined; English is used.");
            uiCulture = string.Empty;
        }

        return new AppSettings
        {
            Language = AppLanguages.ForCulture(uiCulture),
            QuarantineFolder = systemDriveRoot + AppSettings.DefaultQuarantineFolderName,
        };
    }

    private string SystemDriveRoot()
    {
        string? root = null;
        try
        {
            root = _environment.GetKnownFolder(KnownFolder.SystemDrive);
        }
        catch (SystemIoException e)
        {
            _logger.LogWarning(e, "Settings: the system drive cannot be determined.");
        }

        if (root is { Length: >= 2 } && char.IsAsciiLetter(root[0]) && root[1] == ':')
        {
            return char.ToUpperInvariant(root[0]) + @":\";
        }

        _logger.LogWarning("Settings: the system drive cannot be determined; {Root} is assumed.", FallbackSystemDriveRoot);
        return FallbackSystemDriveRoot;
    }

    private string SettingsPath() => _dataDirectory.RootPath + "\\" + FileName;

    private static void Validate(AppSettings settings)
    {
        if (!Enum.IsDefined(settings.Theme))
        {
            throw new ArgumentOutOfRangeException(nameof(settings), settings.Theme, "Undefined theme.");
        }

        if (!Enum.IsDefined(settings.Language))
        {
            throw new ArgumentOutOfRangeException(nameof(settings), settings.Language, "Undefined language.");
        }

        if (settings.QuarantineRetentionDays is < AppSettings.MinRetentionDays or > AppSettings.MaxRetentionDays)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), settings.QuarantineRetentionDays, "Quarantine retention is out of range.");
        }

        if (settings.PermanentDeleteThresholdBytes is < AppSettings.MinPermanentDeleteThresholdBytes or > AppSettings.MaxPermanentDeleteThresholdBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), settings.PermanentDeleteThresholdBytes, "Permanent delete threshold is out of range.");
        }

        if (settings.QuarantineLimitBytes is < AppSettings.MinQuarantineLimitBytes or > AppSettings.MaxQuarantineLimitBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), settings.QuarantineLimitBytes, "Quarantine limit is out of range.");
        }
    }

    private static void AddAll(List<string> list, IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            Add(list, path);
        }
    }

    private static void Add(List<string> list, string path, string? unless = null)
    {
        if (path.Length > 0
            && (unless is null || !path.Equals(unless, StringComparison.OrdinalIgnoreCase))
            && !list.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            list.Add(path);
        }
    }

    private enum ReadOutcome
    {
        Missing,
        Read,
        Unreadable,
        Failed,
    }
}
