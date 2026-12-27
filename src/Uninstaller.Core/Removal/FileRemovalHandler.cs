using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Quarantine;

namespace Uninstaller.Core.Removal;

public sealed class FileRemovalHandler : IRemovalHandler, IRestoreHandler
{
    public bool CanRestore(QuarantineItem item) => QuarantineLayout.IsFileSystemKind(item.Kind);

    public int RestoreOrder(QuarantineItem item) => 10;

    public Task<RestoreOutcome> RestoreAsync(RestoreAction action) => Task.FromResult(FileRestore.Execute(action));

    public bool CanHandle(FindingTarget target) => target is FileSystemTarget;

    public Task<RemovalOutcome> RemoveAsync(RemovalAction action, QuarantineSession session)
    {
        var file = (FileSystemTarget)action.Target;
        var identity = action.Identity ?? throw new ArgumentException("Source identity required.", nameof(action));
        if (action.Permanent && session.Info.Mode == QuarantineMode.PermanentByUserChoice)
        {
            return Task.FromResult(Delete(file, action, identity, session));
        }

        var result = session.MoveChecked(file.Path.Value, action.Kind, action.SizeBytes, identity, action.ValidateTree);
        var error = result.Remaining.FirstOrDefault()?.Reason;
        RemovalOutcome outcome = result.Status switch
        {
            FileMoveStatus.Moved => new(RemovalStatus.Quarantined, MovedBytes: result.MovedBytes, Moved: result.Moved.Count),
            FileMoveStatus.Partial => new(RemovalStatus.Failed, "Partial", result.MovedBytes, result.Moved.Count, result.Remaining.Count),
            FileMoveStatus.UnsupportedVolume => new(RemovalStatus.Skipped, "UnsupportedVolume"),
            _ when result.Failure is { } failure => new(RemovalStatus.Failed, failure.Kind.ToString()),
            _ when error == IoErrorKind.CheckFailed => new(RemovalStatus.Skipped, "CheckFailed"),
            _ when error == IoErrorKind.NotFound => new(RemovalStatus.AlreadyAbsent),
            _ when error is IoErrorKind.WrongEntryType or IoErrorKind.LinkInPath => new(RemovalStatus.Skipped, "ObjectChanged"),
            _ when error == IoErrorKind.AccessDenied && identity.HardLinkCount > 1 => new(RemovalStatus.Failed, "MultipleHardLinks"),
            _ => new(RemovalStatus.Failed, error?.ToString() ?? "MoveFailed"),
        };
        return Task.FromResult(outcome with { StopOperation = result.StopOperation });
    }

    /// <summary>F-055: one file or one link (as a link), only when the executor set <see cref="RemovalAction.Permanent"/>. A folder is never
    /// deleted permanently (ValidateTree marks a whole-folder action - refused here as a defence).</summary>
    private static RemovalOutcome Delete(FileSystemTarget file, RemovalAction action, FileObjectIdentity identity, QuarantineSession session)
    {
        if (action.ValidateTree is not null)
        {
            return new(RemovalStatus.Skipped, "S-10");
        }

        var result = session.DeleteChecked(file.Path.Value, action.Kind, action.SizeBytes, identity);
        RemovalOutcome outcome = result switch
        {
            { Status: FileDeleteStatus.Deleted } => new(RemovalStatus.DeletedPermanently, MovedBytes: result.DeletedBytes, Moved: 1),
            { Status: FileDeleteStatus.UnsupportedVolume } => new(RemovalStatus.Skipped, "UnsupportedVolume"),
            { Failure: { } failure } => new(RemovalStatus.Failed, failure.Kind.ToString()),
            { Error: IoErrorKind.CheckFailed } => new(RemovalStatus.Skipped, "CheckFailed"),
            { Error: IoErrorKind.NotFound } => new(RemovalStatus.AlreadyAbsent),
            { Error: IoErrorKind.WrongEntryType or IoErrorKind.LinkInPath } => new(RemovalStatus.Skipped, "ObjectChanged"),
            { Error: IoErrorKind.DirectoryNotEmpty } => new(RemovalStatus.Skipped, "NotEmpty"),
            _ => new(RemovalStatus.Failed, result.Error?.ToString() ?? "DeleteFailed"),
        };
        return outcome with { StopOperation = result.StopOperation };
    }
}
