using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

/// <summary>Kind of a mutating call made on a fake (FR-23).</summary>
public enum MutationKind
{
    CreateRegistryKey,
    SetRegistryValue,
    DeleteRegistryValue,
    DeleteRegistryKeyTree,
    CreateDirectory,
    CreateProtectedDirectory,
    CreateNewProtectedDirectory,
    SetAttributes,
    Move,
    DeleteFile,
    DeleteEmptyDirectory,
    DeleteReparsePoint,
    WriteFileAtomic,
    AppendLine,
    FlushToDisk,
}

/// <summary>One mutating attempt on a fake.</summary>
/// <param name="Sequence">Order across all fakes sharing the log, starting at 1.</param>
/// <param name="Kind">Operation.</param>
/// <param name="Target">Path or registry key "HKLM\SOFTWARE\X" — logical, as passed by the caller.</param>
/// <param name="View">Registry view for registry mutations; null for FS.</param>
/// <param name="Detail">Value name (registry) or destination path (Move).</param>
/// <param name="Failure">Null if the operation succeeded; otherwise the category it failed with. Failed attempts are logged too.</param>
/// <param name="PhysicalTarget">The object the fake actually resolved and applied the operation to; null if resolution failed
/// (e.g. LinkInPath, NotFound on a parent). FS: volume root + names as stored, never through a link — so it equals Target
/// ignoring case. Registry: "HKLM\..."/"HKCU\..." physical key after view mapping and System-link resolution
/// (e.g. Registry32 "SOFTWARE\X" -> "HKLM\SOFTWARE\WOW6432Node\X"; a 32-bit App Paths key -> its shared 64-bit key);
/// for a deleted link — the link key itself.</param>
public sealed record Mutation(
    long Sequence,
    MutationKind Kind,
    string Target,
    RegistryView? View = null,
    string? Detail = null,
    IoErrorKind? Failure = null,
    string? PhysicalTarget = null)
{
    /// <summary>Irreversible removal: DeleteFile, DeleteEmptyDirectory, DeleteReparsePoint, DeleteRegistryValue, DeleteRegistryKeyTree.
    /// Does NOT cover quarantine (Move).</summary>
    public bool IsHardDeletion => Kind is MutationKind.DeleteFile or MutationKind.DeleteEmptyDirectory or MutationKind.DeleteReparsePoint
                                       or MutationKind.DeleteRegistryValue or MutationKind.DeleteRegistryKeyTree;

    /// <summary>Anything that takes Target away from its place: a hard deletion or a Move (quarantine, S-12).
    /// The canonical check "nothing was removed" is Assert.Empty(log.Removals).</summary>
    public bool IsRemoval => IsHardDeletion || Kind == MutationKind.Move;
}

/// <summary>Thread-safe, ordered across all fakes sharing it. Setup methods (Add*, Mark*, Deny*, Replace*) are NOT logged.</summary>
public sealed class MutationLog
{
    private readonly Lock _gate = new();
    private readonly List<Mutation> _items = [];

    /// <summary>Snapshot of all recorded mutations in order.</summary>
    public IReadOnlyList<Mutation> All => Snapshot(static _ => true);

    /// <summary>Snapshot of removals (hard deletions and moves), attempts included, in order. "Nothing was removed" = empty.</summary>
    public IReadOnlyList<Mutation> Removals => Snapshot(static m => m.IsRemoval);

    /// <summary>Snapshot of hard deletions (successful or not) in order. Does NOT cover quarantine (Move) — see <see cref="Removals"/>.</summary>
    public IReadOnlyList<Mutation> HardDeletions => Snapshot(static m => m.IsHardDeletion);

    /// <summary>"Nothing was touched at all".</summary>
    public bool IsEmpty
    {
        get
        {
            lock (_gate)
            {
                return _items.Count == 0;
            }
        }
    }

    internal Mutation Record(
        MutationKind kind,
        string target,
        RegistryView? view = null,
        string? detail = null,
        IoErrorKind? failure = null,
        string? physicalTarget = null)
    {
        lock (_gate)
        {
            var mutation = new Mutation(_items.Count + 1, kind, target, view, detail, failure, physicalTarget);
            _items.Add(mutation);
            return mutation;
        }
    }

    private List<Mutation> Snapshot(Func<Mutation, bool> filter)
    {
        lock (_gate)
        {
            return [.. _items.Where(filter)];
        }
    }
}
