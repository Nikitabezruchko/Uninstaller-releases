namespace Uninstaller.Core.Abstractions;

/// <summary>
/// Synchronous file-system primitives (ADR-002).
///
/// Paths are LITERAL (ADR-009 p.7): fully qualified "X:\..." or "\\server\share\...", '\' separators, no "\\?\" prefix
/// (Platform adds it internally, so Win32 path rewriting never happens), length up to 32 767 (FR-14). Nothing is trimmed,
/// collapsed or expanded: relative path, '/', empty, "." or ".." segment — ArgumentException; a segment ending with '.' or ' ' —
/// SystemIoException(InvalidPath) outside quarantine source operations, queries included (Win32 would see it as its "twin" without the trailing
/// characters). Entries with such names are still returned by enumeration, as data.
/// Names are case-insensitive (ordinal ignore case). Exception: directories with the per-directory case-sensitivity flag (WSL),
/// verified by F-003; Core must never take "names differ only in case" as proof that they are one object.
///
/// Link rule (S-13, ADR-009 p.3):
/// - Queries (Exists, GetEntry, EnumerateDirectory, EnumerateRecursive, TryGetLongPath, ReadAllBytes, GetEntrySecurity,
///   GetObjectIdentity):
///   intermediate segments are resolved as by the OS (a query THROUGH a junction reaches the target).
/// - Mutating operations (CreateDirectory, CreateProtectedDirectory, CreateNewProtectedDirectory, SetAttributes, Move — both paths, DeleteFile,
///   DeleteEmptyDirectory, DeleteReparsePoint, WriteAllBytesAtomic, AppendLine): no segment between the volume root and the last
///   segment may be a reparse point of ANY kind (junction, symlink, mount point, cloud placeholder, unknown tag) — LinkInPath,
///   before any change. Implementations guarantee this atomically against concurrent changes by other processes: the object
///   checked is the object changed (no "check, then reopen by string").
/// - The LAST segment is never followed by any operation: queries describe the link itself; content/mutating operations on a
///   link fail with WrongEntryType, except DeleteReparsePoint/Move/SetAttributes which act on the link itself.
/// - Recursive enumeration never descends into any reparse point.
///
/// Point reads of a missing path return false/null; everything else on a missing path throws NotFound.
/// "Cannot tell" (AccessDenied, Other) is always an exception, never false/null. Thread-safe. No safety checks (ADR-001 p.6).
/// There is no recursive delete and no copy.
/// </summary>
public interface IFileSystem
{
    /// <summary>Literal quarantine sources may include twins. Never follows any reparse point, including ancestors.</summary>
    FileSystemEntry? GetQuarantineSource(string path);

    /// <summary>Identity of the entry itself. Reject every intermediate reparse point.</summary>
    FileObjectIdentity? GetQuarantineSourceIdentity(string path);

    /// <summary>One level of a plain directory, same path rules as GetQuarantineSource.</summary>
    IReadOnlyList<FileSystemEntry> ListQuarantineSource(string path);

    /// <summary>Move with literal quarantine source rules. Destination remains strict.
    /// Check the Directory and ReparsePoint bits, expected identity and optionally emptiness on the rename handle.
    /// Mismatch: WrongEntryType. An unreadable identity or contents: CheckFailed.</summary>
    void MoveToQuarantine(string sourcePath, string destinationPath, FileAttributes expectedAttributes, FileObjectIdentity? expectedIdentity = null, bool requireEmpty = false);

    /// <summary>Create missing parents with inherited ACLs and literal quarantine path rules.</summary>
    void CreateRestoreDirectory(string path);

    /// <summary>Checked rename to a literal destination. No replacement or cross-volume moves.</summary>
    void MoveFromQuarantine(string sourcePath, string destinationPath, FileAttributes expectedAttributes, FileObjectIdentity expectedIdentity);

    // ---- queries ----

    /// <summary>True if an entry (file, directory or link — even a dangling one) exists at path.</summary>
    /// <exception cref="SystemIoException">AccessDenied, InvalidPath, Other.</exception>
    bool Exists(string path);

    /// <summary>The entry itself, or null if it does not exist.</summary>
    /// <exception cref="SystemIoException">AccessDenied, InvalidPath, Other.</exception>
    FileSystemEntry? GetEntry(string path);

    /// <summary>Immediate children. path must be a directory that is not a reparse point (else WrongEntryType).</summary>
    /// <exception cref="SystemIoException">NotFound, AccessDenied, WrongEntryType, InvalidPath, Other.</exception>
    IReadOnlyList<FileSystemEntry> EnumerateDirectory(string path);

    /// <summary>
    /// All descendants, lazily, pre-order (a directory before its contents; order among siblings unspecified).
    /// Reparse points are yielded once and never descended into (FR-7). A subdirectory whose contents cannot be listed is yielded
    /// with ContentError set and enumeration continues (FR-8). Malformed path (ArgumentException) is thrown by the call itself;
    /// errors on path itself (as EnumerateDirectory) are thrown on the first MoveNext. Cancellation: the caller checks its token
    /// between items.
    /// </summary>
    IEnumerable<FileSystemEntry> EnumerateRecursive(string path);

    /// <summary>
    /// Expands 8.3 segments: full long path with the case stored by the FS, or null if the path does not exist
    /// (input is never returned as "expanded", FR-10).
    /// </summary>
    /// <exception cref="SystemIoException">AccessDenied, InvalidPath, Other.</exception>
    string? TryGetLongPath(string path);

    /// <summary>Whole file. Final segment must be a regular file (WrongEntryType otherwise).</summary>
    /// <exception cref="SystemIoException">NotFound, AccessDenied, Busy, WrongEntryType, InvalidPath, Other.</exception>
    byte[] ReadAllBytes(string path);

    /// <summary>Same checks as ReadAllBytes. Consume borrowed chunks until EOF or false. Do not retain the memory.</summary>
    void ReadChunks(string path, Func<ReadOnlyMemory<byte>, bool> consume);

    /// <summary>Security of the entry itself (never of a link target), or null if it does not exist.</summary>
    /// <exception cref="SystemIoException">AccessDenied, InvalidPath, Other — "cannot tell".</exception>
    EntrySecurity? GetEntrySecurity(string path);

    /// <summary>Identity of the entry itself (volume serial number, file ID, number of hard links), or null if it does not exist.</summary>
    /// <exception cref="SystemIoException">AccessDenied, InvalidPath, Other — "cannot tell".</exception>
    FileObjectIdentity? GetObjectIdentity(string path);

    // ---- mutating ----

    /// <summary>
    /// Creates the directory and missing parents. Existing intermediate segments must not be reparse points (LinkInPath);
    /// missing ones are created. Existing directory — no-op; existing file — AlreadyExists; existing reparse point (even a
    /// directory junction) — WrongEntryType.
    /// </summary>
    /// <exception cref="SystemIoException">NotFound (volume), AccessDenied, AlreadyExists, WrongEntryType, LinkInPath, InvalidPath, Other.</exception>
    void CreateDirectory(string path);

    /// <summary>
    /// Creates the directory (the parent must exist — NotFound) or, if it exists, rewrites its DACL: inheritance off,
    /// SYSTEM and Administrators full control, Users read&amp;execute when grantUsersRead; owner Administrators (FR-13).
    /// path being a reparse point or a file — WrongEntryType (the ACL is never applied through a link).
    /// </summary>
    /// <exception cref="SystemIoException">NotFound, AccessDenied, WrongEntryType, LinkInPath, InvalidPath, Other.</exception>
    void CreateProtectedDirectory(string path, bool grantUsersRead);

    /// <summary>
    /// Like <see cref="CreateProtectedDirectory"/>, but ONLY creates: anything at path (a directory, a file, a link) —
    /// AlreadyExists, nothing is changed. The directory has the protected owner/DACL from the first moment (the security
    /// descriptor is passed to the create call). The parent must exist (NotFound); the link rule of mutations applies.
    /// </summary>
    /// <exception cref="SystemIoException">NotFound, AccessDenied, AlreadyExists, LinkInPath, InvalidPath, Other.</exception>
    void CreateNewProtectedDirectory(string path, bool grantUsersRead);

    /// <summary>
    /// Sets the attribute set of the entry itself (link, not target). Allowed flags: ReadOnly, Hidden, System,
    /// Archive, NotContentIndexed (others — ArgumentException).
    /// </summary>
    /// <exception cref="SystemIoException">NotFound, AccessDenied, Busy, LinkInPath, InvalidPath, Other.</exception>
    void SetAttributes(string path, FileAttributes attributes);

    /// <summary>
    /// Renames/moves a file, directory or link (the link itself) within ONE volume (FR-11). No copy fallback, no overwrite.
    /// Different volume — CrossVolume, checked before any write. The link rule applies to sourcePath and to the parent chain of
    /// destinationPath (LinkInPath); the order between CrossVolume and LinkInPath is unspecified, both come before any change.
    /// Destination exists (any entry, including a dangling link) — AlreadyExists; destination parent missing — NotFound;
    /// source or (for a directory) anything inside it busy — Busy; destination inside source — InvalidPath.
    /// </summary>
    /// <exception cref="SystemIoException">NotFound, AccessDenied, Busy, AlreadyExists, CrossVolume, LinkInPath, InvalidPath, Other.</exception>
    void Move(string sourcePath, string destinationPath);

    /// <summary>Deletes one regular file. Directory or reparse point — WrongEntryType; ReadOnly — AccessDenied; busy — Busy.</summary>
    /// <exception cref="SystemIoException">NotFound, AccessDenied, Busy, WrongEntryType, LinkInPath, InvalidPath, Other.</exception>
    void DeleteFile(string path);

    /// <summary>
    /// Deletes an empty directory that is not a reparse point. Not empty — DirectoryNotEmpty; link — WrongEntryType;
    /// ReadOnly — AccessDenied; the attribute is not cleared by the primitive.
    /// </summary>
    /// <exception cref="SystemIoException">NotFound, AccessDenied, Busy, DirectoryNotEmpty, WrongEntryType, LinkInPath, InvalidPath, Other.</exception>
    void DeleteEmptyDirectory(string path);

    /// <summary>
    /// Deletes the link itself (file or directory reparse point of any kind); the target is untouched (S-13, FR-22).
    /// Not a reparse point — WrongEntryType; ReadOnly — AccessDenied; the attribute is not cleared by the primitive.
    /// </summary>
    /// <exception cref="SystemIoException">NotFound, AccessDenied, Busy, DirectoryNotEmpty, WrongEntryType, LinkInPath, InvalidPath, Other.</exception>
    void DeleteReparsePoint(string path);

    /// <summary>
    /// Writes "&lt;path&gt;.tmp" next to the file, flushes it to disk, then atomically replaces path with it (FR-12).
    /// On failure the original file is intact. Parent must exist. Others may read the file meanwhile.
    /// path or an existing "&lt;path&gt;.tmp" being a reparse point or a directory, or an existing ".tmp" with several hard links —
    /// WrongEntryType; the link is never written through.
    /// </summary>
    /// <exception cref="SystemIoException">NotFound, AccessDenied, Busy, WrongEntryType, LinkInPath, InvalidPath, Other.</exception>
    void WriteAllBytesAtomic(string path, ReadOnlyMemory<byte> content);

    /// <summary>
    /// Appends UTF-8 (no BOM) line + "\n", creating the file if missing, and flushes to disk before returning.
    /// line containing '\r' or '\n' — ArgumentException (one record = one line, JSONL). File stays readable by others.
    /// path being a reparse point, a directory or a file with several hard links — WrongEntryType (never written through).
    /// </summary>
    /// <exception cref="SystemIoException">NotFound, AccessDenied, Busy, WrongEntryType, LinkInPath, InvalidPath, Other.</exception>
    void AppendLine(string path, string line);
}
