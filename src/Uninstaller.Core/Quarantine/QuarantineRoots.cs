using System.Globalization;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Storage;

namespace Uninstaller.Core.Quarantine;

/// <summary>Result of opening a root: the volume ID of the root, or why the quarantine of the volume is unavailable.</summary>
internal readonly record struct RootOpenResult(string? VolumeId, QuarantineFailure? Failure);

/// <summary>
/// Choice, creation and checks of quarantine roots (F-038 FR-1–FR-6, FR-13; design §4.2, §4.3). The only place of the marker
/// rule for the settings folder and of the FR-5 checks. Opening successes are cached by root path (a later open only checks that
/// the root is still a plain directory); failures are not cached here (the session caches them for its volume).
/// </summary>
internal sealed class QuarantineRoots
{
    private const string AdministratorsSid = "S-1-5-32-544";
    private const string SystemSid = "S-1-5-18";
    private const int MaxAttempts = 3;

    /// <summary>Marker content while a weakened root is being secured (normally the marker is empty).</summary>
    private static readonly byte[] SecuringState = "securing"u8.ToArray();
    private const FileAttributes RootAttributes = FileAttributes.Hidden | FileAttributes.System;
    private const FileAttributes SettableAttributes =
        FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive | FileAttributes.NotContentIndexed;

    private readonly IFileSystem _files;
    private readonly ISystemEnvironment _environment;
    private readonly ISettingsStore _settings;
    private readonly ISafetyGuard _guard;
    private readonly IJournal _journal;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Func<VolumeInfo, string>? _rootOverride;
    private readonly Lock _gate = new();
    private int _untrustedMarks;

    /// <summary>Changes whenever a record is marked untrusted — the one write to a manifest that ignores the reservation of its
    /// operation; whoever keeps a read manifest must read it again then.</summary>
    internal int UntrustedMarks => Volatile.Read(ref _untrustedMarks);
    private readonly Dictionary<string, string> _opened = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="rootOverride">Tests only (S-17): the root of a volume, instead of the settings/volume-root rule.</param>
    public QuarantineRoots(
        IFileSystem files,
        ISystemEnvironment environment,
        ISettingsStore settings,
        ISafetyGuard guard,
        IJournal journal,
        TimeProvider time,
        ILogger logger,
        Func<VolumeInfo, string>? rootOverride)
    {
        _files = files;
        _environment = environment;
        _settings = settings;
        _guard = guard;
        _journal = journal;
        _time = time;
        _logger = logger;
        _rootOverride = rootOverride;
    }

    // ---- FR-1: supported volumes ----

    /// <summary>The volume of path if the quarantine may be on it (FR-1), else null.</summary>
    public VolumeInfo? SupportedVolumeFor(string path)
    {
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
        {
            return null;
        }

        try
        {
            var root = path[..3];
            if (_environment.GetDriveAliasTarget(root) is not null || VolumePolicy.Resolve(_environment, root) is not { } volume)
            {
                return null;
            }

            // A mounted volume is itself a reparse point. Never resolve a source (or its parent) through one.
            var last = path.LastIndexOf('\\');
            try
            {
                if (last > 2 && _files.GetQuarantineSource(path[..last]) is { IsReparsePoint: true })
                {
                    return null;
                }
            }
            catch (SystemIoException e) when (e.Kind == IoErrorKind.InvalidPath)
            {
                // Plan can preserve non-Win32 strings as manifest data. Source operations reject them before any rename.
            }

            return volume;
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            _logger.LogWarning(e, "Quarantine: the volume of {Path} cannot be determined; not supported.", path);
            return null;
        }
    }

    /// <summary>The system volume if it is supported, else null (registry and other non-FS items go there, FR-8).</summary>
    public VolumeInfo? SystemVolume()
    {
        var drive = _environment.GetKnownFolder(KnownFolder.SystemDrive);
        return drive is { Length: >= 2 } && char.IsAsciiLetter(drive[0]) && drive[1] == ':'
            ? SupportedVolumeFor(char.ToUpperInvariant(drive[0]) + @":\")
            : null;
    }

    /// <summary>FR-1: local fixed NTFS/ReFS volume with a drive letter (not a subst alias), writable.</summary>
    public bool IsSupported(VolumeInfo volume)
    {
        var root = volume.RootPath;
        try
        {
            return VolumePolicy.Supports(_environment, volume) && _environment.GetDriveAliasTarget(root) is null;
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            _logger.LogWarning(e, "Quarantine: cannot tell whether {Root} is a drive alias; not supported.", root);
            return false;
        }
    }

    // ---- FR-2, FR-3: the root of a volume (reads only) ----

    /// <summary>The root path for a supported volume; FromSettings — the folder of the settings (its parent may be created).</summary>
    public (string Path, bool FromSettings) RootPathFor(VolumeInfo volume)
    {
        if (_rootOverride is not null)
        {
            return (_rootOverride(volume), false);
        }

        var defaultRoot = volume.RootPath + QuarantineLayout.RootFolderName;
        if (!volume.IsSystem)
        {
            return (defaultRoot, false);
        }

        return SettingsFolder(defaultRoot) is { } folder ? (folder, true) : (defaultRoot, false);
    }

    /// <summary>FR-2: the folder of the settings if it may be used, else null (warning logged). Before this only reads happen.</summary>
    private string? SettingsFolder(string defaultRoot)
    {
        string configured;
        try
        {
            configured = _settings.Current.QuarantineFolder;
        }
        catch (InvalidOperationException e)
        {
            _logger.LogWarning(e, "Quarantine: the settings are not loaded; the default folder {Default} is used.", defaultRoot);
            return null;
        }

        if (IsSame(configured, defaultRoot))
        {
            return null;
        }

        // F-008 FR-23 at every open: a folder written in settings.json is never exempt from S-19/S-03/S-13.
        var verdict = _guard.ValidateQuarantineFolder(configured);
        if (!verdict.IsAllowed || verdict.Target is not FileSystemTarget target)
        {
            _logger.LogWarning(
                "Quarantine: the folder {Folder} from the settings is not allowed ({Rule} {Reason}, subject: {Subject}); the default {Default} is used.",
                configured, verdict.Rule?.ToCode(), verdict.Reason, verdict.Subject, defaultRoot);
            return null;
        }

        var folder = target.Path.Value;
        if (IsSame(folder, defaultRoot))
        {
            return null;
        }

        try
        {
            var entry = _files.GetEntry(folder);
            if (entry is null)
            {
                return folder;
            }

            if (!entry.IsDirectory || entry.IsReparsePoint)
            {
                _logger.LogWarning("Quarantine: the folder {Folder} from the settings is not a folder; the default {Default} is used.", folder, defaultRoot);
                return null;
            }

            // A foreign folder with data is never taken over (AC-6, AC-34): only an empty one or one with our marker.
            var children = _files.EnumerateDirectory(folder);
            if (children.Count > 0 && !children.Any(c => c.Name.Equals(QuarantineLayout.MarkerFileName, StringComparison.OrdinalIgnoreCase)))
            {
                _logger.LogWarning(
                    "Quarantine: the folder {Folder} from the settings is not empty and has no quarantine marker; it is not changed, the default {Default} is used.",
                    folder, defaultRoot);
                return null;
            }

            return folder;
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            _logger.LogWarning(e, "Quarantine: the folder {Folder} from the settings cannot be checked; the default {Default} is used.", folder, defaultRoot);
            return null;
        }
    }

    // ---- FR-4 – FR-6: opening ----

    /// <summary>Creates the root or checks (and if needed secures) the existing one. Never follows a link, never writes outside it.</summary>
    public RootOpenResult Open(string root, bool createParent)
    {
        lock (_gate)
        {
            try
            {
                if (_opened.TryGetValue(root, out var cached))
                {
                    if (_files.GetEntry(root) is { IsDirectory: true, IsReparsePoint: false })
                    {
                        return new RootOpenResult(cached, null);
                    }

                    _opened.Remove(root);
                }

                var result = OpenCore(root, createParent);
                if (result.VolumeId is { } volumeId)
                {
                    _opened[root] = volumeId;
                }

                return result;
            }
            catch (Exception e) when (e is SystemIoException or ArgumentException)
            {
                _logger.LogError(e, "Quarantine: the root {Root} is unavailable: {Reason}", root, e.Message);
                return Unavailable(root, (e as SystemIoException)?.Kind ?? IoErrorKind.Other);
            }
        }
    }

    private RootOpenResult OpenCore(string root, bool createParent)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var entry = _files.GetEntry(root);
            if (entry is null)
            {
                if (createParent && Parent(root) is { } parent && !_files.Exists(parent))
                {
                    _files.CreateDirectory(parent);
                }

                try
                {
                    // FR-4: only new — the protected ACL is in the create call itself.
                    _files.CreateNewProtectedDirectory(root, grantUsersRead: false);
                }
                catch (SystemIoException e) when (e.Kind == IoErrorKind.AlreadyExists)
                {
                    // Something appeared meanwhile (AC-30): it is examined as an existing root, never taken over by creation.
                    continue;
                }

                _files.SetAttributes(root, RootAttributes);
                _files.WriteAllBytesAtomic(QuarantineLayout.Join(root, QuarantineLayout.MarkerFileName), ReadOnlyMemory<byte>.Empty);
                return Ready(root);
            }

            if (entry.IsReparsePoint || !entry.IsDirectory)
            {
                _logger.LogError("Quarantine: the root {Root} is a link or a file; it is not used and not changed.", root);
                return Unavailable(root);
            }

            // FR-5: owner and (for a weakened ACL) content are checked before any change of the root.
            var security = _files.GetEntrySecurity(root);
            if (security is null)
            {
                continue;
            }

            if (!IsTrusted(security.OwnerSid))
            {
                _logger.LogError(
                    "Quarantine: the root {Root} is unusable: owner is not Administrators/SYSTEM ({Owner}); nothing is changed.", root, security.OwnerSid);
                return Unavailable(root);
            }

            if ((!(security.OnlyAdministratorsCanWrite && security.DaclProtected) || SecuringPending(root)) && !SecureWeakRoot(root))
            {
                return Unavailable(root);
            }

            if (!_files.Exists(QuarantineLayout.Join(root, QuarantineLayout.MarkerFileName)))
            {
                _files.WriteAllBytesAtomic(QuarantineLayout.Join(root, QuarantineLayout.MarkerFileName), ReadOnlyMemory<byte>.Empty);
            }

            if ((entry.Attributes & RootAttributes) != RootAttributes)
            {
                _files.SetAttributes(root, (entry.Attributes & SettableAttributes) | RootAttributes);
            }

            return Ready(root);
        }

        _logger.LogError("Quarantine: the root {Root} keeps changing; it is not used.", root);
        return Unavailable(root);
    }

    private RootOpenResult Ready(string root)
    {
        var identity = _files.GetObjectIdentity(root)
            ?? throw new SystemIoException(IoErrorKind.NotFound, root, "The quarantine root vanished.");
        return new RootOpenResult(QuarantineLayout.VolumeId(identity.VolumeSerialNumber), null);
    }

    /// <summary>
    /// Design §4.3 (+ P-13 review R1-2, R1-4, R1-5): an existing root with a trusted owner but a weakened ACL, or one whose
    /// securing was not finished (marker in the "securing" state). False — unusable. Before any change: nothing inside is a
    /// link, a hard-linked file or owned by anyone but SYSTEM/Administrators. The marker says "securing" from before the ACL
    /// fix until everything inside is verified writable by administrators only and every record is marked untrusted — an
    /// unfinished securing is redone at the next open, and until then the root is not trusted as it is.
    /// </summary>
    private bool SecureWeakRoot(string root)
    {
        // 1. Nothing inside through which fixing the ACL could reach a foreign object, nothing planted by another user.
        if (!ContentIsSafe(root, requireAdministratorsOnlyWrite: false))
        {
            return false;
        }

        // 2. Pass 1: every earlier record becomes untrusted. A record of a newer schema cannot be marked (nothing is appended to
        // it, FR-12) — the root is then not secured at all.
        var manifests = RecordManifests(root);
        foreach (var (operationId, manifest) in manifests)
        {
            if (Read(manifest, operationId, root) is { } read && read.Part.Flags.HasFlag(QuarantineRecordFlags.IncompatibleVersion))
            {
                _logger.LogError(
                    "Quarantine: the root {Root} has a weakened ACL and a record of a newer version {Manifest}; nothing is changed.", root, manifest);
                return false;
            }
        }

        foreach (var (operationId, manifest) in manifests)
        {
            MarkUntrustedIfNeeded(root, operationId, manifest);
        }

        // 3. The journal first: no record of the event — no change (P-13 §1, О-2 M-1).
        if (!JournalSecuring(root, manifests.Count, JournalResult.Ok))
        {
            _logger.LogError("Quarantine: the journal cannot record securing the root {Root}; its ACL is not changed.", root);
            return false;
        }

        _logger.LogWarning("Quarantine: the root {Root} had a weakened ACL; {Count} record(s) marked untrusted, the ACL is being fixed.", root, manifests.Count);
        try
        {
            if (!FixAndVerify(root))
            {
                JournalSecuring(root, manifests.Count, JournalResult.Error);
                return false;
            }
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            JournalSecuring(root, manifests.Count, JournalResult.Error);
            throw;
        }

        return true;
    }

    /// <summary>Design §4.3 p. 4–5 with the "securing" marker state around them; false — the root stays "securing".</summary>
    private bool FixAndVerify(string root)
    {
        var marker = QuarantineLayout.Join(root, QuarantineLayout.MarkerFileName);

        // Persisted before the ACL changes: a crash or a failure from here on leaves the root to be secured again.
        _files.WriteAllBytesAtomic(marker, SecuringState);

        // R1-4: the content check once more right before the fix — the window for planting a link is as short as possible.
        if (!ContentIsSafe(root, requireAdministratorsOnlyWrite: false))
        {
            return false;
        }

        // 4. The ACL.
        _files.CreateProtectedDirectory(root, grantUsersRead: false);

        // The marker anew: a new file under the fixed ACL, no handle opened before the fix reaches it.
        _files.WriteAllBytesAtomic(marker, SecuringState);

        // 5. Pass 2: records planted or changed between pass 1 and the fix.
        var late = 0;
        foreach (var (operationId, manifest) in RecordManifests(root))
        {
            if (MarkUntrustedIfNeeded(root, operationId, manifest))
            {
                late++;
            }
        }

        if (late > 0)
        {
            _logger.LogWarning("Quarantine: {Count} more record(s) in {Root} marked untrusted after the ACL fix.", late, root);
        }

        // 6. Nothing inside may stay writable by others (an explicit entry survives the fix): otherwise a record could lose its mark.
        if (!ContentIsSafe(root, requireAdministratorsOnlyWrite: true))
        {
            return false;
        }

        _files.WriteAllBytesAtomic(marker, ReadOnlyMemory<byte>.Empty);
        return true;
    }

    /// <summary>
    /// Every entry inside the root at any depth: readable, not a link, not a file with several hard links, owned by SYSTEM or
    /// Administrators and, if <paramref name="requireAdministratorsOnlyWrite"/>, writable by them only. False — logged.
    /// </summary>
    private bool ContentIsSafe(string root, bool requireAdministratorsOnlyWrite)
    {
        foreach (var entry in _files.EnumerateRecursive(root))
        {
            if (entry.ContentError is { } error)
            {
                _logger.LogError("Quarantine: the root {Root} cannot be checked ({Error} at {Entry}); it is not used.", root, error, entry.Path);
                return false;
            }

            if (entry.IsReparsePoint)
            {
                _logger.LogError("Quarantine: the root {Root} has a weakened ACL and contains a link {Entry}; it is not used.", root, entry.Path);
                return false;
            }

            if (!entry.IsDirectory && _files.GetObjectIdentity(entry.Path) is { HardLinkCount: > 1 })
            {
                _logger.LogError(
                    "Quarantine: the root {Root} has a weakened ACL and contains a file with several hard links {Entry}; it is not used.", root, entry.Path);
                return false;
            }

            var security = _files.GetEntrySecurity(entry.Path);
            if (security is null || !IsTrusted(security.OwnerSid))
            {
                _logger.LogError(
                    "Quarantine: the root {Root} has a weakened ACL and contains {Entry} owned by another user ({Owner}); it is not used.",
                    root, entry.Path, security?.OwnerSid);
                return false;
            }

            if (requireAdministratorsOnlyWrite && !security.OnlyAdministratorsCanWrite)
            {
                _logger.LogError(
                    "Quarantine: {Entry} in the root {Root} stays writable by non-administrators after the ACL fix; the root is not used.", entry.Path, root);
                return false;
            }
        }

        return true;
    }

    private bool JournalSecuring(string root, int untrustedRecords, JournalResult result)
    {
        var entryData = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["untrustedRecords"] = untrustedRecords.ToString(CultureInfo.InvariantCulture),
        };
        var written = _journal.WriteAsync(new JournalEntry(JournalActionKind.QuarantineRootSecured, result)
        {
            Target = new JournalTarget(JournalTargetType.FileSystem, root),
            Data = entryData,
        }).GetAwaiter().GetResult();
        if (!written.Succeeded)
        {
            _logger.LogError("Quarantine: the journal cannot record securing the root {Root} ({Result}): {Error}.", root, result, written.Error);
        }

        return written.Succeeded;
    }

    /// <summary>Appends the Untrusted line unless the manifest already has one (or is of a newer schema). True — appended.</summary>
    private bool MarkUntrustedIfNeeded(string root, Guid operationId, string manifest)
    {
        if (Read(manifest, operationId, root) is not { } read
            || read.Part.Flags.HasFlag(QuarantineRecordFlags.Untrusted)
            || read.Part.Flags.HasFlag(QuarantineRecordFlags.IncompatibleVersion))
        {
            return false;
        }

        MarkUntrusted(root, manifest);
        return true;
    }

    /// <summary>The marker is not in its normal (empty) state: a securing was started and not finished — it is redone.</summary>
    private bool SecuringPending(string root)
    {
        try
        {
            return _files.ReadAllBytes(QuarantineLayout.Join(root, QuarantineLayout.MarkerFileName)).Length > 0;
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
        {
            return false;
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.WrongEntryType)
        {
            // A link or a folder in place of the marker: never trusted as it is.
            return true;
        }
    }

    private void MarkUntrusted(string root, string manifest)
    {
        Interlocked.Increment(ref _untrustedMarks); // before and after: a reader in between reads again
        try
        {
            JsonLines.TerminateLastLine(_files, manifest);
            _files.AppendLine(manifest, ManifestCodec.EncodeUntrusted(_time.GetUtcNow(), root));
        }
        finally
        {
            Interlocked.Increment(ref _untrustedMarks);
        }
    }

    /// <summary>The manifest, read; null if it is missing.</summary>
    private ManifestReadResult? Read(string manifest, Guid operationId, string root)
    {
        try
        {
            return ManifestReader.Read(_files.ReadAllBytes(manifest), operationId, root, manifest);
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
        {
            return null;
        }
    }

    /// <summary>FR-14 selection: record folders of the root that have a manifest file.</summary>
    private List<(Guid OperationId, string Manifest)> RecordManifests(string root)
    {
        var result = new List<(Guid, string)>();
        foreach (var child in _files.EnumerateDirectory(root))
        {
            if (!QuarantineLayout.IsRecordFolder(child, out var operationId))
            {
                continue;
            }

            var manifest = QuarantineLayout.Join(child.Path, QuarantineLayout.ManifestFileName);
            if (_files.GetEntry(manifest) is { IsDirectory: false, IsReparsePoint: false })
            {
                result.Add((operationId, manifest));
            }
        }

        return result;
    }

    // ---- FR-13: roots to list; reconciliation ----

    /// <summary>
    /// FR-13: "$UninstallerQuarantine" of every supported volume, the current and every previous folder of the settings that
    /// F-008 FR-23 allows (others: a warning, nothing read). Normalized, without duplicates. Creates and changes nothing.
    /// </summary>
    public IReadOnlyList<string> EnumerationRoots() => EnumerationRoots(out _);

    /// <summary><paramref name="incomplete"/>: the volumes or the settings could not be read, so roots may be missing.</summary>
    public IReadOnlyList<string> EnumerationRoots(out bool incomplete)
    {
        incomplete = false;
        var roots = new List<string>();
        IReadOnlyList<VolumeInfo> volumes;
        try
        {
            volumes = _environment.GetVolumes();
        }
        catch (SystemIoException e)
        {
            _logger.LogWarning(e, "Quarantine: the volumes cannot be listed.");
            incomplete = true;
            volumes = [];
        }

        foreach (var volume in volumes.Where(IsSupported))
        {
            Add(roots, _rootOverride?.Invoke(volume) ?? volume.RootPath + QuarantineLayout.RootFolderName);
        }

        if (_rootOverride is not null)
        {
            return roots;
        }

        AppSettings settings;
        try
        {
            settings = _settings.Current;
        }
        catch (InvalidOperationException e)
        {
            _logger.LogWarning(e, "Quarantine: the settings are not loaded; the folders from the settings are not listed.");
            incomplete = true;
            return roots;
        }

        foreach (var folder in settings.PreviousQuarantineFolders.Prepend(settings.QuarantineFolder))
        {
            var verdict = _guard.ValidateQuarantineFolder(folder);
            if (verdict.IsAllowed && verdict.Target is FileSystemTarget target)
            {
                Add(roots, target.Path.Value);
            }
            else
            {
                _logger.LogWarning(
                    "Quarantine: the folder {Folder} from the settings is not allowed ({Rule} {Reason}); it is not read.",
                    folder, verdict.Rule?.ToCode(), verdict.Reason);
            }
        }

        return roots;
    }

    /// <summary>Design §4.6: the root passes the FR-5 checks as it is (plain folder, trusted owner, protected ACL) — no change needed.</summary>
    public bool IsTrustedAsIs(string root)
    {
        try
        {
            if (_files.GetEntry(root) is not { IsDirectory: true, IsReparsePoint: false })
            {
                return false;
            }

            var security = _files.GetEntrySecurity(root);
            return security is not null && IsTrusted(security.OwnerSid) && security.OnlyAdministratorsCanWrite && security.DaclProtected
                   && !SecuringPending(root);
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            _logger.LogWarning(e, "Quarantine: the root {Root} cannot be checked.", root);
            return false;
        }
    }

    private static void Add(List<string> roots, string root)
    {
        var path = root.Length > 3 ? root.TrimEnd('\\') : root;
        if (!roots.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            roots.Add(path);
        }
    }

    private static bool IsSame(string a, string b) =>
        (a.Length > 3 ? a.TrimEnd('\\') : a).Equals(b.Length > 3 ? b.TrimEnd('\\') : b, StringComparison.OrdinalIgnoreCase);

    private static string? Parent(string path)
    {
        var slash = path.LastIndexOf('\\');
        return slash <= 2 ? null : path[..slash];
    }

    private static bool IsTrusted(string ownerSid) => ownerSid is SystemSid or AdministratorsSid;

    private static RootOpenResult Unavailable(string root, IoErrorKind? error = null) =>
        new(null, new QuarantineFailure(QuarantineFailureKind.QuarantineUnavailable, root, error));
}
