namespace Uninstaller.Testing.Fakes;

/// <summary>Contract operations of <see cref="FakeFileSystem"/>, for fault injection and call counters.</summary>
public enum FakeFileSystemOperation
{
    Exists,
    GetEntry,
    EnumerateDirectory,
    EnumerateRecursive,
    TryGetLongPath,
    ReadAllBytes,
    GetEntrySecurity,
    CreateDirectory,
    CreateProtectedDirectory,
    CreateNewProtectedDirectory,
    SetAttributes,
    Move,
    DeleteFile,
    DeleteEmptyDirectory,
    DeleteReparsePoint,

    /// <summary>First step of WriteAllBytesAtomic: writing "&lt;path&gt;.tmp". Faults are keyed by the target path.</summary>
    AtomicWriteTemp,

    /// <summary>Second step of WriteAllBytesAtomic: replacing the target. Faults are keyed by the target path (AC-16).</summary>
    AtomicReplace,
    AppendLine,
    GetObjectIdentity,
    GetQuarantineSourceIdentity,
    GetQuarantineSource,
    ListQuarantineSource,
}
