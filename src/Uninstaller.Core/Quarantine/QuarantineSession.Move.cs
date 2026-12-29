using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Quarantine;

public sealed partial class QuarantineSession
{
    /// <summary>One indivisible target WITHOUT the identity check: only tests of the move itself. Production code uses <see cref="MoveChecked"/> (S-14).</summary>
    internal Task<FileMoveResult> MoveAsync(string source, QuarantineItemKind kind, long sizeBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(source);
        ArgumentOutOfRangeException.ThrowIfNegative(sizeBytes);
        if (!QuarantineLayout.IsFileSystemKind(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        return Task.Run(() => MoveTree(new Work(source, kind, sizeBytes)), cancellationToken);
    }

    private sealed record Work(string Path, QuarantineItemKind Kind, long Size, int? RetryIndex = null, long BytesBefore = 0);

    // The executor owns fallback: only individually checked descendants can be attempted.
    internal FileMoveResult MoveChecked(string source, QuarantineItemKind kind, long sizeBytes,
        FileObjectIdentity identity, Func<bool>? validate, IReadOnlyDictionary<string, string>? data = null,
        Func<string, bool>? validateMoved = null) =>
        MoveTree(new Work(source, kind, sizeBytes), identity, validate, data, validateMoved);

    private FileMoveResult MoveTree(Work root, FileObjectIdentity? identity = null, Func<bool>? validate = null,
        IReadOnlyDictionary<string, string>? data = null, Func<string, bool>? validateMoved = null)
    {
        var changed = false;
        var pending = new Stack<Work>();
        pending.Push(root);
        List<QuarantineItemHandle> moved = [];
        List<FileMoveIssue> remaining = [];
        long bytes = 0;
        QuarantineFailure? failure = null;
        while (pending.TryPop(out var work))
        {
            // Remaining is in depth-first order. A retry would also pick up every rejected replacement below it.
            if (work.RetryIndex is { } retry && remaining.Skip(retry).Any(i => i.Reason == IoErrorKind.WrongEntryType))
            {
                continue;
            }

            if (_store.Roots.SupportedVolumeFor(work.Path) is null)
            {
                failure = new QuarantineFailure(QuarantineFailureKind.VolumeNotSupported, work.Path);
                remaining.Add(new FileMoveIssue(work.Path, IoErrorKind.CrossVolume));
                break;
            }

            var (entry, error) = ReadSource(work.Path);
            var kind = entry is null ? work.Kind : KindOf(entry);
            if (kind != work.Kind && (identity is not null || kind != QuarantineItemKind.Link))
            {
                // Permission to move a leaf does not cover a replacement tree.
                error = IoErrorKind.WrongEntryType;
            }

            var size = work.RetryIndex.HasValue ? Math.Max(0, work.Size - (bytes - work.BytesBefore))
                : entry is null ? work.Size
                : kind == QuarantineItemKind.Link ? 0
                : work == root ? work.Size
                : kind == QuarantineItemKind.Directory && error is null ? MeasureDirectory(work.Path)
                : entry.Length;
            var attributes = entry?.Attributes ?? 0;
            var request = new QuarantinePlanRequest(kind, work.Path, QuarantineSlotKind.Files, size, attributes);
            var plan = Plan(data is null ? request : request with { Data = data });
            if (plan.Item is not { } item)
            {
                failure = plan.Failure!;
                remaining.Add(new FileMoveIssue(work.Path, failure.IoError ?? IoErrorKind.Other));
                break;
            }

            var attempted = error is null;
            error ??= TryMove(work.Path, item.SlotPath!, attributes, identity, validate);
            // S-10: the set is compared again where nothing can be added to it; something new - the folder goes back.
            if (error is null && validateMoved is not null && !AsChecked(validateMoved, item.SlotPath!))
            {
                if (PutBack(item.SlotPath!, work.Path, attributes, identity!))
                {
                    error = IoErrorKind.WrongEntryType;
                }
                else
                {
                    changed = true;
                }
            }

            if (error is null)
            {
                moved.Add(item);
                bytes += size;
                if (work.RetryIndex is { } start)
                {
                    // This slot also contains every child left behind by the earlier attempts.
                    remaining.RemoveRange(start, remaining.Count - start);
                }

                failure = Complete(item, QuarantineOutcome.Moved);
            }
            else
            {
                var index = work.RetryIndex ?? remaining.Count;
                var issue = new FileMoveIssue(work.Path, error.Value);
                if (work.RetryIndex.HasValue)
                {
                    remaining[index] = issue;
                }
                else
                {
                    remaining.Add(issue);
                }

                failure = Complete(item, QuarantineOutcome.Failed, error.Value.ToString());
                if (identity is null && failure is null && attempted && kind == QuarantineItemKind.Directory && !work.RetryIndex.HasValue
                    && error is not (IoErrorKind.NotFound or IoErrorKind.CrossVolume or IoErrorKind.WrongEntryType))
                {
                    try
                    {
                        var children = Files.ListQuarantineSource(work.Path);
                        pending.Push(new Work(work.Path, kind, size, index, bytes));
                        for (var i = children.Count - 1; i >= 0; --i)
                        {
                            var child = children[i];
                            pending.Push(new Work(child.Path, KindOf(child), child.Length));
                        }
                    }
                    catch (Exception e) when (e is SystemIoException or ArgumentException)
                    {
                        remaining[index] = new FileMoveIssue(work.Path, Reason(e));
                    }
                }
            }

            if (failure is not null)
            {
                break;
            }
        }

        var status = moved.Count > 0 ? (remaining.Count == 0 ? FileMoveStatus.Moved : FileMoveStatus.Partial)
            : failure?.Kind == QuarantineFailureKind.VolumeNotSupported ? FileMoveStatus.UnsupportedVolume : FileMoveStatus.Failed;
        return new FileMoveResult(OperationId, status, moved, bytes, remaining, failure,
            failure?.Kind == QuarantineFailureKind.ManifestWriteFailed)
        { ChangedInQuarantine = changed };
    }

    private static bool AsChecked(Func<string, bool> validate, string slot)
    {
        try
        {
            return validate(slot);
        }
        catch (Exception)
        {
            return false; // any doubt: the folder goes back
        }
    }

    /// <summary>Never replaces: whatever took the place meanwhile keeps the folder in quarantine.</summary>
    private bool PutBack(string slot, string source, FileAttributes attributes, FileObjectIdentity identity)
    {
        try
        {
            Files.MoveFromQuarantine(slot, source, attributes, identity);
            return true;
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            _store.Logger.LogError(e, "Quarantine: {Source} changed during its move and cannot be put back; it stays in quarantine.", source);
            return false;
        }
    }

    private static QuarantineItemKind KindOf(FileSystemEntry entry) => entry.IsReparsePoint ? QuarantineItemKind.Link
        : entry.IsDirectory ? QuarantineItemKind.Directory : QuarantineItemKind.File;

    private static IoErrorKind Reason(Exception e) => e is SystemIoException io ? io.Kind : IoErrorKind.InvalidPath;

    private (FileSystemEntry? Entry, IoErrorKind? Error) ReadSource(string path)
    {
        try
        {
            return Files.GetQuarantineSource(path) is { } entry ? (entry, null) : (null, IoErrorKind.NotFound);
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            return (null, Reason(e));
        }
    }

    private IoErrorKind? TryMove(string path, string destination, FileAttributes expectedAttributes, FileObjectIdentity? identity, Func<bool>? validate)
    {
        try
        {
            try
            {
                if (validate is not null && !validate())
                {
                    return IoErrorKind.WrongEntryType;
                }
            }
            catch (Exception)
            {
                return IoErrorKind.CheckFailed;
            }

            Files.MoveToQuarantine(path, destination, expectedAttributes, identity,
                requireEmpty: identity is not null && validate is null && expectedAttributes.HasFlag(FileAttributes.Directory)
                    && !expectedAttributes.HasFlag(FileAttributes.ReparsePoint));
            return null;
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            return Reason(e);
        }
    }

    // Only during fallback. Unreadable portions contribute no bytes.
    private long MeasureDirectory(string path)
    {
        var folders = new Stack<string>();
        folders.Push(path);
        long total = 0;
        while (folders.TryPop(out var folder))
        {
            try
            {
                foreach (var child in Files.ListQuarantineSource(folder))
                {
                    if (child.IsReparsePoint)
                    {
                        continue;
                    }

                    if (child.IsDirectory)
                    {
                        folders.Push(child.Path);
                    }
                    else
                    {
                        total += child.Length;
                    }
                }
            }
            catch (Exception e) when (e is SystemIoException or ArgumentException)
            {
                // A failed size estimate does not prevent an atomic rename.
            }
        }

        return total;
    }
}
