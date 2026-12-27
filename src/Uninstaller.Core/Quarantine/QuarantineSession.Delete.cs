using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Quarantine;

public enum FileDeleteStatus
{
    Deleted,
    Failed,
    UnsupportedVolume,
}

/// <summary>Deleted = the object is really gone, even if recording the outcome failed (then StopOperation forbids further writes).</summary>
public sealed record FileDeleteResult(FileDeleteStatus Status, long DeletedBytes, IoErrorKind? Error, QuarantineFailure? Failure, bool StopOperation);

public sealed partial class QuarantineSession
{
    /// <summary>
    /// F-055 FR-3/FR-4, the ONLY permanent deletion of a file-system object (S-12 exception): only in a session of the mode
    /// <see cref="QuarantineMode.PermanentByUserChoice"/>, one object (a file or a link as a link; the Directory branch is a defence, unused) after F-049 checked it.
    /// Order: intent in the manifest (not written - nothing is deleted) → type and identity again → delete → outcome.
    /// </summary>
    /// <exception cref="InvalidOperationException">The session is not in the permanent mode.</exception>
    internal FileDeleteResult DeleteChecked(string source, QuarantineItemKind kind, long sizeBytes, FileObjectIdentity identity)
    {
        if (Info.Mode != QuarantineMode.PermanentByUserChoice)
        {
            throw new InvalidOperationException("Permanent deletion needs a session of the PermanentByUserChoice mode.");
        }

        ArgumentException.ThrowIfNullOrEmpty(source);
        ArgumentNullException.ThrowIfNull(identity);
        if (!QuarantineLayout.IsFileSystemKind(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        if (_store.Roots.SupportedVolumeFor(source) is null)
        {
            return new(FileDeleteStatus.UnsupportedVolume, 0, IoErrorKind.CrossVolume,
                new QuarantineFailure(QuarantineFailureKind.VolumeNotSupported, source), false);
        }

        var (entry, error) = ReadSource(source);
        if (entry is not null && KindOf(entry) != kind)
        {
            error = IoErrorKind.WrongEntryType;
        }

        var plan = Plan(new QuarantinePlanRequest(kind, source, null, kind == QuarantineItemKind.File ? sizeBytes : 0, entry?.Attributes ?? 0));
        if (plan.Item is not { } item)
        {
            var failure = plan.Failure!;
            return new(failure.Kind == QuarantineFailureKind.VolumeNotSupported ? FileDeleteStatus.UnsupportedVolume : FileDeleteStatus.Failed,
                0, failure.IoError ?? IoErrorKind.Other, failure,
                failure.Kind == QuarantineFailureKind.ManifestWriteFailed);
        }

        if (error is null)
        {
            error = TryDelete(source, kind, identity);
        }

        if (error is not null)
        {
            var failed = Complete(item, QuarantineOutcome.Failed, error.Value.ToString());
            return new(FileDeleteStatus.Failed, 0, error, failed, failed?.Kind == QuarantineFailureKind.ManifestWriteFailed);
        }

        var recording = Complete(item, QuarantineOutcome.DeletedPermanently);
        return new(FileDeleteStatus.Deleted, kind == QuarantineItemKind.File ? sizeBytes : 0, null, recording,
            recording?.Kind == QuarantineFailureKind.ManifestWriteFailed);
    }

    private IoErrorKind? TryDelete(string path, QuarantineItemKind kind, FileObjectIdentity identity)
    {
        try
        {
            if (Files.GetQuarantineSourceIdentity(path) != identity)
            {
                return IoErrorKind.WrongEntryType;
            }

            switch (kind)
            {
                case QuarantineItemKind.Link:
                    Files.DeleteReparsePoint(path);
                    break;
                case QuarantineItemKind.Directory:
                    Files.DeleteEmptyDirectory(path);
                    break;
                default:
                    Files.DeleteFile(path);
                    break;
            }

            return null;
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            return Reason(e);
        }
    }
}
