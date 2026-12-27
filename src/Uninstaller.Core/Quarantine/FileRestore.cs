using System.Globalization;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Safety;

namespace Uninstaller.Core.Quarantine;

internal static class FileRestore
{
    internal static bool ValidSlot(QuarantineItem item) => item.Slot is { } slot
        && QuarantineLayout.IsValidSlot(slot) && slot.StartsWith(@"files\", StringComparison.Ordinal);

    internal static bool SameVolume(QuarantineItem item, ISystemEnvironment environment, IFileSystem files) =>
        SameVolume(item, RootVolumeId(item.RootPath, environment, files));

    /// <param name="rootVolumeId">The result of <see cref="RootVolumeId"/> for the part's root (may be cached per root).</param>
    internal static bool SameVolume(QuarantineItem item, string? rootVolumeId) =>
        rootVolumeId is not null && rootVolumeId == item.VolumeId
        && QuarantineLayout.IsOnVolume(item.Source, QuarantineLayout.VolumeRootOf(item.RootPath));

    /// <summary>The id of the fixed local volume holding the root; null if the drive is not supported, is an alias or unreadable.</summary>
    internal static string? RootVolumeId(string rootPath, ISystemEnvironment environment, IFileSystem files)
    {
        var root = QuarantineLayout.VolumeRootOf(rootPath);
        return VolumePolicy.Resolve(environment, root) is not null && environment.GetDriveAliasTarget(root) is null
            && files.GetQuarantineSourceIdentity(rootPath) is { } identity
            ? QuarantineLayout.VolumeId(identity.VolumeSerialNumber) : null;
    }

    public static RestoreOutcome Execute(RestoreAction action)
    {
        var item = action.Item;
        var store = action.Store ?? throw new ArgumentException("A restore action is created by RestoreExecutor only.", nameof(action));
        var files = store.Files;
        if (!ValidSlot(item))
        {
            return new(RestoreStatus.Corrupt, "InvalidSlot");
        }

        if (PathNormalizer.RestorePath(item.Source) is not { } original)
        {
            return InvalidName;
        }

        if (!SameVolume(item, store.Environment, files))
        {
            return new(RestoreStatus.VolumeChanged, "VolumeChanged");
        }

        var slot = QuarantineLayout.Join(QuarantineLayout.RecordFolderOf(item.ManifestPath), item.Slot!);
        FileSystemEntry? entry;
        FileObjectIdentity? identity;
        try
        {
            entry = files.GetQuarantineSource(slot);
            identity = files.GetQuarantineSourceIdentity(slot);
        }
        catch (SystemIoException e) when (e.Kind is IoErrorKind.LinkInPath or IoErrorKind.WrongEntryType)
        {
            return new(RestoreStatus.Corrupt, "UnsafeSlot");
        }

        if (entry is null || identity is null)
        {
            return new(RestoreStatus.Missing, "MissingSlot");
        }

        if (QuarantineLayout.VolumeId(identity.VolumeSerialNumber) != item.VolumeId)
        {
            return new(RestoreStatus.VolumeChanged, "VolumeChanged");
        }

        var kind = entry.IsReparsePoint ? QuarantineItemKind.Link
            : entry.IsDirectory ? QuarantineItemKind.Directory : QuarantineItemKind.File;
        if (kind != item.Kind)
        {
            return new(RestoreStatus.Corrupt, "WrongKind");
        }

        for (var n = 1; ; n++)
        {
            var path = n == 1 ? original : Alternative(original, entry.IsDirectory, n);
            if (path is null)
            {
                return InvalidName;
            }

            if (Check(action, store.Guard, path, entry.IsDirectory) is { } rejected)
            {
                return rejected;
            }

            if (files.GetQuarantineSource(path.Value) is null)
            {
                var parent = path.Parent!;
                if (!parent.IsVolumeRoot && files.GetQuarantineSource(parent.Value) is null)
                {
                    files.CreateRestoreDirectory(parent.Value);

                    // Created parents stay even if the move below is refused or fails (S-12: restore never deletes) — R1-6.
                    store.Logger.LogInformation("Restore created missing parents of {Path}", parent.Value);

                    // The created parents are rechecked before the move; without them the check above is still current.
                    if (Check(action, store.Guard, path, entry.IsDirectory) is { } changed)
                    {
                        return changed;
                    }
                }

                try
                {
                    files.MoveFromQuarantine(slot, path.Value, entry.Attributes, identity);
                    return new(n == 1 ? RestoreStatus.Restored : RestoreStatus.Renamed, ActualPath: path.Value);
                }
                catch (SystemIoException e) when (e.Kind == IoErrorKind.AlreadyExists)
                {
                    // The destination appeared between Recheck and the non-replacing rename.
                }
            }

            if (action.Policy != FileConflictPolicy.KeepBoth)
            {
                return new(RestoreStatus.Conflict, "PathExists");
            }
        }
    }

    private static RestoreOutcome? Check(RestoreAction action, ISafetyGuard guard, NormalizedPath path, bool directory)
    {
        var twin = new NormalizedPath(path.RootValue, [.. path.Segments.Select(s => s.TrimEnd(' ', '.'))]);
        foreach (var candidate in twin == path ? new[] { path } : [twin, path])
        {
            var verdict = guard.Recheck(new FileSystemTarget(candidate, directory), action.Context);
            if (!verdict.IsAllowed)
            {
                return new(RestoreStatus.Rejected, verdict.Reason.ToString(), Rule: verdict.Rule);
            }
        }

        return action.Context.Index is null ? new(RestoreStatus.Rejected, "IndexUnavailable", Rule: SafetyRuleId.S05) : null;
    }

    private static NormalizedPath? Alternative(NormalizedPath path, bool directory, int number)
    {
        var dot = directory ? -1 : path.Name.LastIndexOf('.');
        var index = dot > 0 && dot != path.Name.Length - 1 ? path.Value.Length - path.Name.Length + dot : path.Value.Length;
        return PathNormalizer.RestorePath(path.Value.Insert(index, string.Create(CultureInfo.InvariantCulture, $" ({number})")));
    }

    private static readonly RestoreOutcome InvalidName = new(RestoreStatus.Rejected, "InvalidDestination", Rule: SafetyRuleId.S19);
}
