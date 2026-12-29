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
        var result = session.MoveChecked(file.Path.Value, action.Kind, action.SizeBytes, identity, action.ValidateTree, action.ItemData,
            action.ValidateMoved);
        var error = result.Remaining.FirstOrDefault()?.Reason;
        RemovalOutcome outcome = result.Status switch
        {
            _ when result.ChangedInQuarantine => new(RemovalStatus.Failed, RemovalItemResult.ChangedDuringMove, result.MovedBytes, result.Moved.Count),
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
}
