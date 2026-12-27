using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Storage;

namespace Uninstaller.Core.Quarantine;

/// <summary>
/// One operation = one removal target (FR-7). Nothing is written until the first <see cref="Plan"/>; the part on a volume (record
/// folder + header) is created with its first item (FR-8). Not thread-safe: the executor calls it sequentially from its background
/// thread (ADR-002 p.3).
/// </summary>
public sealed partial class QuarantineSession
{
    private readonly QuarantineStore _store;
    private readonly QuarantineHeader _header;
    private readonly Dictionary<string, Part> _parts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, QuarantineFailure> _unavailable = new(StringComparer.OrdinalIgnoreCase);

    private volatile bool _ended;

    /// <summary>The removal that owns the session has finished (F-043: the record stops being "live"). The session writes nothing
    /// after this: the record may be purged from now on.</summary>
    internal void End()
    {
        _ended = true;
        _store.EndSession(OperationId);
    }

    internal QuarantineSession(QuarantineStore store, Guid operationId, QuarantineSessionInfo info, DateTimeOffset startedUtc)
    {
        _store = store;
        OperationId = operationId;
        Info = info;
        _header = new QuarantineHeader(operationId, info, startedUtc, ManifestCodec.SchemaVersion);
    }

    public Guid OperationId { get; }

    public QuarantineSessionInfo Info { get; }

    private IFileSystem Files => _store.Files;

    private IRegistry Registry => _store.Registry;

    /// <summary>
    /// FR-1–FR-6, FR-8–FR-10: resolves the part of the volume, allocates the slot, writes Planned and flushes it. Item = the caller
    /// may act; Failure = it must not (the slot and the item number are never reused).
    /// </summary>
    /// <exception cref="ArgumentException">A malformed request (programming error).</exception>
    public QuarantinePlanResult Plan(QuarantinePlanRequest request)
    {
        Validate(request);
        if (_ended)
        {
            return new QuarantinePlanResult(null, Ended());
        }

        var isFileSystem = QuarantineLayout.IsFileSystemKind(request.Kind);
        var (part, failure) = GetPart(isFileSystem ? request.Source : null);
        if (part is null)
        {
            return new QuarantinePlanResult(null, failure);
        }

        var number = ++part.LastItem;
        try
        {
            string? slot = null;
            string? slotPath = null;
            if (request.Slot is { } kind)
            {
                // FR-9: a number is never reused, also when something already occupies it (a leftover after a crash, AC-14).
                var next = part.LastSlots.GetValueOrDefault(kind) + 1;
                while (Files.Exists(QuarantineLayout.Join(part.RecordPath, QuarantineLayout.SlotName(kind, next))))
                {
                    next++;
                }

                part.LastSlots[kind] = next;
                slot = QuarantineLayout.SlotName(kind, next);
                slotPath = QuarantineLayout.Join(part.RecordPath, slot);
                if (!part.SlotFolders.Contains(kind))
                {
                    // Inherits the protected ACL of the root.
                    Files.CreateDirectory(QuarantineLayout.Join(part.RecordPath, QuarantineLayout.SlotFolder(kind)));
                    part.SlotFolders.Add(kind);
                }
            }

            Append(part, ManifestCodec.EncodePlanned(_store.Time.GetUtcNow(), number, request, part.VolumeId, slot));
            return new QuarantinePlanResult(new QuarantineItemHandle(OperationId, number, part.ManifestPath, slotPath, part.VolumeId), null);
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            return new QuarantinePlanResult(null, WriteFailed(part, e, $"Planned of {request.Source}"));
        }
    }

    /// <summary>FR-10: Moved | PendingReboot | Failed | DeletedPermanently | PartiallyDeleted, flushed. Null = written.</summary>
    /// <exception cref="ArgumentException">An item of another session or an outcome this call does not write.</exception>
    public QuarantineFailure? Complete(QuarantineItemHandle item, QuarantineOutcome outcome, string? reasonCode = null) =>
        Complete(item, outcome, reasonCode, remaining: null);

    /// <summary>As <see cref="Complete(QuarantineItemHandle, QuarantineOutcome, string?)"/>; <paramref name="remaining"/> — the keys
    /// left by an interrupted deletion of a registry key (F-039 FR-9), only with PartiallyDeleted.</summary>
    /// <exception cref="ArgumentException">remaining with another outcome, an item of another session, or an outcome this call
    /// does not write.</exception>
    public QuarantineFailure? Complete(QuarantineItemHandle item, QuarantineOutcome outcome, string? reasonCode, IReadOnlyList<string>? remaining)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (outcome is not (QuarantineOutcome.Moved or QuarantineOutcome.PendingReboot or QuarantineOutcome.Failed
            or QuarantineOutcome.DeletedPermanently or QuarantineOutcome.PartiallyDeleted))
        {
            throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Not an outcome of an action.");
        }

        if (remaining is not null && outcome != QuarantineOutcome.PartiallyDeleted)
        {
            throw new ArgumentException("Remaining keys are written only with PartiallyDeleted.", nameof(remaining));
        }

        var part = item.OperationId == OperationId
            ? _parts.Values.FirstOrDefault(p => p.HeaderWritten && p.ManifestPath.Equals(item.ManifestPath, StringComparison.OrdinalIgnoreCase))
            : null;
        if (part is null || item.Number < 1 || item.Number > part.LastItem)
        {
            throw new ArgumentException("The item does not belong to this session.", nameof(item));
        }

        if (_ended)
        {
            return Ended();
        }

        try
        {
            Append(part, ManifestCodec.EncodeOutcome(_store.Time.GetUtcNow(), item.Number, outcome, reasonCode, remaining));
            return null;
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            return WriteFailed(part, e, $"{outcome} of item {item.Number}");
        }
    }

    private QuarantineFailure Ended()
    {
        _store.Logger.LogError("Quarantine: the session of operation {Operation} has ended; nothing is written.", OperationId);
        return new QuarantineFailure(QuarantineFailureKind.NotAppendable, null);
    }

    private (Part? Part, QuarantineFailure? Failure) GetPart(string? sourcePath)
    {
        var roots = _store.Roots;
        var volume = sourcePath is null ? roots.SystemVolume() : roots.SupportedVolumeFor(sourcePath);
        if (volume is null)
        {
            _store.Logger.LogInformation("Quarantine: the volume of {Path} is not supported; the item is skipped.", sourcePath ?? "<system volume>");
            return (null, new QuarantineFailure(QuarantineFailureKind.VolumeNotSupported, sourcePath));
        }

        if (_unavailable.TryGetValue(volume.RootPath, out var known))
        {
            return (null, known);
        }

        if (!_parts.TryGetValue(volume.RootPath, out var part))
        {
            var (root, fromSettings) = roots.RootPathFor(volume);
            var opened = roots.Open(root, fromSettings);
            if (opened.Failure is { } failure)
            {
                // "Unavailable until the next attempt" = the next session (design §4.2).
                _unavailable[volume.RootPath] = failure;
                return (null, failure);
            }

            var record = QuarantineLayout.Join(root, OperationId.ToString("D"));
            part = new Part(record, QuarantineLayout.Join(record, QuarantineLayout.ManifestFileName), opened.VolumeId!);
            _parts[volume.RootPath] = part;
        }

        if (!part.HeaderWritten)
        {
            try
            {
                Files.CreateDirectory(part.RecordPath);
                Append(part, ManifestCodec.EncodeHeader(_header));
                part.HeaderWritten = true;
            }
            catch (Exception e) when (e is SystemIoException or ArgumentException)
            {
                return (null, WriteFailed(part, e, "the header"));
            }
        }

        return (part, null);
    }

    /// <summary>One flushed line; after a failed write the next one first terminates a possibly cut last line (FR-12).</summary>
    private void Append(Part part, string line)
    {
        try
        {
            if (part.NeedsTermination)
            {
                JsonLines.TerminateLastLine(Files, part.ManifestPath);
                part.NeedsTermination = false;
            }

            Files.AppendLine(part.ManifestPath, line);
        }
        catch
        {
            part.NeedsTermination = true;
            throw;
        }
    }

    private QuarantineFailure WriteFailed(Part part, Exception e, string what)
    {
        _store.Logger.LogError(e, "Quarantine: cannot write {What} to {Manifest}: {Reason}", what, part.ManifestPath, e.Message);
        return new QuarantineFailure(
            QuarantineFailureKind.ManifestWriteFailed,
            part.ManifestPath,
            e is SystemIoException io ? io.Kind : IoErrorKind.InvalidPath);
    }

    private static void Validate(QuarantinePlanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Enum.IsDefined(request.Kind) || request.Kind == QuarantineItemKind.Unknown)
        {
            throw new ArgumentOutOfRangeException(nameof(request), request.Kind, "Undefined item kind.");
        }

        ArgumentException.ThrowIfNullOrEmpty(request.Source, nameof(request));
        ArgumentOutOfRangeException.ThrowIfNegative(request.SizeBytes, nameof(request));
        if (request.Slot is { } slot && !Enum.IsDefined(slot))
        {
            throw new ArgumentOutOfRangeException(nameof(request), slot, "Undefined slot kind.");
        }

        var isFileSystem = QuarantineLayout.IsFileSystemKind(request.Kind);
        if (isFileSystem ? request.Slot is not (null or QuarantineSlotKind.Files) : request.Slot == QuarantineSlotKind.Files)
        {
            throw new ArgumentException($"Slot {request.Slot} does not fit item kind {request.Kind}.", nameof(request));
        }

        if (request.Data is null || request.Data.Any(pair => pair.Key is null || pair.Value is null))
        {
            throw new ArgumentException("Data is null or has a null key or value.", nameof(request));
        }
    }

    private sealed class Part(string recordPath, string manifestPath, string volumeId)
    {
        public string RecordPath { get; } = recordPath;

        public string ManifestPath { get; } = manifestPath;

        public string VolumeId { get; } = volumeId;

        public bool HeaderWritten { get; set; }

        public bool NeedsTermination { get; set; }

        public int LastItem { get; set; }

        public Dictionary<QuarantineSlotKind, int> LastSlots { get; } = [];

        public HashSet<QuarantineSlotKind> SlotFolders { get; } = [];
    }
}
