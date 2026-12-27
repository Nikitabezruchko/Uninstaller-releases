using System.Text;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

/// <summary>
/// In-memory <see cref="IFileSystem"/> (FR-19, FR-21–FR-23). Behaviour = the contract promise (ADR-009 p.3, p.5, p.7): queries
/// follow intermediate links as Windows does; mutations never pass through a reparse point in any intermediate segment
/// (LinkInPath); the last segment is never followed; a segment ending with '.' or ' ' is InvalidPath in every operation.
/// Every mutating attempt is recorded in <see cref="Log"/> with its physical target. Deterministic: children are listed in
/// OrdinalIgnoreCase order, times come from the injected <see cref="TimeProvider"/>.
/// </summary>
public sealed partial class FakeFileSystem : IFileSystem
{
    /// <summary>BUILTIN\Administrators — the default owner of every entry of the fake.</summary>
    public const string AdministratorsSid = "S-1-5-32-544";

    /// <summary>NT AUTHORITY\SYSTEM.</summary>
    public const string SystemSid = "S-1-5-18";

    private const FileAttributes SettableAttributes =
        FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive | FileAttributes.NotContentIndexed;

    private readonly Lock _gate = new();
    private readonly TimeProvider _time;
    private readonly Dictionary<FakeFileSystemOperation, int> _calls = [];
    private readonly Dictionary<string, (IoErrorKind Kind, int Remaining)> _faults = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="log">Shared mutation log; a new one if null.</param>
    /// <param name="time">Clock for entry times; <see cref="TestClock.Create"/> if null.</param>
    public FakeFileSystem(MutationLog? log = null, TimeProvider? time = null)
    {
        Log = log ?? new MutationLog();
        _time = time ?? TestClock.Create();
    }

    public MutationLog Log { get; }

    /// <summary>
    /// Called at the start of every contract operation (operation, path as passed) on the calling thread, before the fake
    /// takes its lock — so the hook may change the world (setup methods) to model a concurrent process, or record the thread.
    /// WriteAllBytesAtomic is reported as <see cref="FakeFileSystemOperation.AtomicWriteTemp"/>.
    /// </summary>
    public Action<FakeFileSystemOperation, string>? OnOperation { get; set; }

    // ---- queries ----

    public bool Exists(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        Notify(FakeFileSystemOperation.Exists, path);
        lock (_gate)
        {
            Count(FakeFileSystemOperation.Exists);
            var parsed = FakePath.Parse(path);
            try
            {
                ThrowIfFault(FakeFileSystemOperation.Exists, parsed);
                return Resolve(parsed).Entry is not null;
            }
            catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
            {
                return false;
            }
        }
    }

    public FileSystemEntry? GetEntry(string path) => ReadEntry(path, false);

    public FileSystemEntry? GetQuarantineSource(string path) => ReadEntry(path, true);

    private static FakePath ParseSource(string path)
    {
        var parsed = FakePath.ParseSetup(path);
        return parsed.IsRoot ? throw Error(IoErrorKind.InvalidPath, parsed) : parsed;
    }

    private FileSystemEntry? ReadEntry(string path, bool quarantineSource)
    {
        ArgumentNullException.ThrowIfNull(path);
        var operation = quarantineSource ? FakeFileSystemOperation.GetQuarantineSource : FakeFileSystemOperation.GetEntry;
        Notify(operation, path);
        lock (_gate)
        {
            Count(operation);
            var parsed = quarantineSource ? ParseSource(path) : FakePath.Parse(path);
            try
            {
                ThrowIfFault(operation, parsed);
                var entry = (quarantineSource ? ResolveForChange(parsed, track: false) : Resolve(parsed)).Entry;
                return entry is null ? null : ToEntry(entry, EntryPath(parsed, entry));
            }
            catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
            {
                return null;
            }
        }
    }

    public IReadOnlyList<FileSystemEntry> EnumerateDirectory(string path) => ListEntries(path, false);

    public IReadOnlyList<FileSystemEntry> ListQuarantineSource(string path) => ListEntries(path, true);

    private IReadOnlyList<FileSystemEntry> ListEntries(string path, bool quarantineSource)
    {
        ArgumentNullException.ThrowIfNull(path);
        var operation = quarantineSource ? FakeFileSystemOperation.ListQuarantineSource : FakeFileSystemOperation.EnumerateDirectory;
        Notify(operation, path);
        lock (_gate)
        {
            Count(operation);
            var parsed = quarantineSource ? ParseSource(path) : FakePath.Parse(path);
            ThrowIfFault(operation, parsed);
            var (node, display) = ListableDirectory(parsed, quarantineSource);
            return Children(node, display);
        }
    }

    public IEnumerable<FileSystemEntry> EnumerateRecursive(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        Notify(FakeFileSystemOperation.EnumerateRecursive, path);
        FakePath? parsed = null;
        try
        {
            // Malformed path (ArgumentException) surfaces at the call site.
            parsed = FakePath.Parse(path);
        }
        catch (SystemIoException)
        {
            // A path error (InvalidPath) is an error on path itself: thrown on the first MoveNext, as the contract says.
        }

        return Walk(path, parsed);
    }

    public string? TryGetLongPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        Notify(FakeFileSystemOperation.TryGetLongPath, path);
        lock (_gate)
        {
            Count(FakeFileSystemOperation.TryGetLongPath);
            var parsed = FakePath.Parse(path);
            try
            {
                ThrowIfFault(FakeFileSystemOperation.TryGetLongPath, parsed);
                if (Resolve(parsed).Entry is null)
                {
                    return null;
                }

                // Every prefix exists (the full path resolved), so each segment resolves; take its stored long name.
                var names = new List<string>(parsed.Segments.Count);
                for (var i = 1; i <= parsed.Segments.Count; i++)
                {
                    var prefix = FakePath.FromParts(parsed.Root, parsed.Segments.Take(i));
                    names.Add(Resolve(prefix).Entry!.Name);
                }

                return FakePath.Combine(parsed.Root, names);
            }
            catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
            {
                return null;
            }
        }
    }

    public void ReadChunks(string path, Func<ReadOnlyMemory<byte>, bool> consume)
    {
        var bytes = ReadAllBytes(path);
        if (bytes.Length != 0) consume(bytes);
    }

    public byte[] ReadAllBytes(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        Notify(FakeFileSystemOperation.ReadAllBytes, path);
        lock (_gate)
        {
            Count(FakeFileSystemOperation.ReadAllBytes);
            var parsed = FakePath.Parse(path);
            ThrowIfFault(FakeFileSystemOperation.ReadAllBytes, parsed);
            var node = Resolve(parsed).Entry ?? throw Error(IoErrorKind.NotFound, parsed);
            if (node.IsDirectory || node.Reparse is not null)
            {
                throw Error(IoErrorKind.WrongEntryType, parsed, "Not a regular file.");
            }

            if (node.Denied)
            {
                throw Error(IoErrorKind.AccessDenied, parsed);
            }

            if (node.Busy && node.BlockReads)
            {
                throw Error(IoErrorKind.Busy, parsed);
            }

            return node.Content is { } content
                ? [.. content]
                : throw new InvalidOperationException($"Setup: '{parsed}' was added by size only and has no content.");
        }
    }

    public EntrySecurity? GetEntrySecurity(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        Notify(FakeFileSystemOperation.GetEntrySecurity, path);
        lock (_gate)
        {
            Count(FakeFileSystemOperation.GetEntrySecurity);
            var parsed = FakePath.Parse(path);
            try
            {
                ThrowIfFault(FakeFileSystemOperation.GetEntrySecurity, parsed);
                var node = Resolve(parsed).Entry;
                if (node is null)
                {
                    return null;
                }

                return node.Denied
                    ? throw Error(IoErrorKind.AccessDenied, parsed)
                    : new EntrySecurity(node.OwnerSid, node.HardLinkCount, OnlyAdministratorsCanWrite(node), node.Security?.InheritanceDisabled ?? false, OnlyAdministratorsCanWrite(node));
            }
            catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
            {
                return null;
            }
        }
    }

    public FileObjectIdentity? GetObjectIdentity(string path) => ReadIdentity(path, false);

    public FileObjectIdentity? GetQuarantineSourceIdentity(string path) => ReadIdentity(path, true);

    private FileObjectIdentity? ReadIdentity(string path, bool source)
    {
        ArgumentNullException.ThrowIfNull(path);
        var operation = source ? FakeFileSystemOperation.GetQuarantineSourceIdentity : FakeFileSystemOperation.GetObjectIdentity;
        Notify(operation, path);
        lock (_gate)
        {
            Count(operation);
            var parsed = source ? ParseSource(path) : FakePath.Parse(path);
            try
            {
                ThrowIfFault(operation, parsed);
                var location = source ? ResolveForChange(parsed, track: false) : Resolve(parsed);
                return location.Entry is { } node
                    ? new FileObjectIdentity(VolumeSerial(location.PhysicalPath), node.FileId, node.HardLinkCount)
                    : null;
            }
            catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
            {
                return null;
            }
        }
    }

    /// <summary>Deterministic serial number of the volume of a physical path (FNV-1a of its root, upper case).</summary>
    private static ulong VolumeSerial(string physicalPath)
    {
        var root = FakePath.Parse(physicalPath).Root.ToUpperInvariant();
        var hash = 14695981039346656037UL;
        foreach (var c in root)
        {
            hash = (hash ^ c) * 1099511628211UL;
        }

        return hash;
    }

    // ---- mutations ----

    public void CreateNewProtectedDirectory(string path, bool grantUsersRead) =>
        Mutate(FakeFileSystemOperation.CreateNewProtectedDirectory, MutationKind.CreateNewProtectedDirectory, path, null, parsed =>
        {
            if (parsed.IsRoot)
            {
                throw Error(IoErrorKind.AlreadyExists, parsed, "A volume root always exists.");
            }

            var location = ResolveForChange(parsed);
            if (location.Entry is not null)
            {
                throw Error(IoErrorKind.AlreadyExists, parsed, "Something exists with this name; nothing is changed.");
            }

            var node = new Node(parsed.LastSegment, isDirectory: true, Now());
            Protect(node, grantUsersRead);
            Attach(location.Parent!, node);
        });

    public void CreateRestoreDirectory(string path) =>
        Mutate(FakeFileSystemOperation.CreateDirectory, MutationKind.CreateDirectory, path, null, CreateDirectoryCore, quarantineSource: true);

    public void CreateDirectory(string path) =>
        Mutate(FakeFileSystemOperation.CreateDirectory, MutationKind.CreateDirectory, path, null, CreateDirectoryCore);

    public void CreateProtectedDirectory(string path, bool grantUsersRead) =>
        Mutate(FakeFileSystemOperation.CreateProtectedDirectory, MutationKind.CreateProtectedDirectory, path, null, parsed =>
        {
            if (parsed.IsRoot)
            {
                throw Error(IoErrorKind.AccessDenied, parsed, "A volume root cannot be protected.");
            }

            var location = ResolveForChange(parsed);
            var node = location.Entry;
            if (node is null)
            {
                node = new Node(parsed.LastSegment, isDirectory: true, Now());
                Attach(location.Parent!, node);
            }
            else if (!node.IsDirectory || node.Reparse is not null)
            {
                throw Error(IoErrorKind.WrongEntryType, parsed, "Not a plain directory; the ACL is never applied through a link.");
            }
            else if (node.Denied)
            {
                throw Error(IoErrorKind.AccessDenied, parsed);
            }

            Protect(node, grantUsersRead);
        });

    /// <summary>
    /// Only SYSTEM/Administrators may change the entry: its own protected DACL, or one inherited from the nearest protected
    /// ancestor (children of a protected directory), and no explicit write entry for Users on it. Caller holds the lock.
    /// </summary>
    private static bool OnlyAdministratorsCanWrite(Node node)
    {
        if (node.ExplicitUsersWrite)
        {
            return false;
        }

        for (Node? current = node; current is not null; current = current.Parent)
        {
            if (current.Security is not null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Owner Administrators, protected DACL (FR-13). Caller holds the lock.</summary>
    private static void Protect(Node node, bool grantUsersRead)
    {
        node.ExplicitUsersWrite = false;
        List<FakeAccessRule> rules =
        [
            new("SYSTEM", FakeAccessRights.FullControl),
            new("Administrators", FakeAccessRights.FullControl),
        ];
        if (grantUsersRead)
        {
            rules.Add(new FakeAccessRule("Users", FakeAccessRights.ReadAndExecute));
        }

        node.Security = new FakeDirectorySecurity(InheritanceDisabled: true, Owner: "Administrators", rules);
        node.OwnerSid = AdministratorsSid;
    }

    public void SetAttributes(string path, FileAttributes attributes)
    {
        if ((attributes & ~SettableAttributes) != 0)
        {
            throw new ArgumentException($"Only {SettableAttributes} can be set; got {attributes}.", nameof(attributes));
        }

        Mutate(FakeFileSystemOperation.SetAttributes, MutationKind.SetAttributes, path, null, parsed =>
        {
            // FILE_WRITE_ATTRIBUTES does not check sharing modes: a file held open by another process is not Busy here
            // (F-003 contract tests; on real Windows Busy is possible only through filters).
            var node = ResolveForChange(parsed).Entry ?? throw Error(IoErrorKind.NotFound, parsed);
            if (parsed.IsRoot)
            {
                throw Error(IoErrorKind.AccessDenied, parsed, "A volume root cannot be changed.");
            }

            if (node.Denied)
            {
                throw Error(IoErrorKind.AccessDenied, parsed);
            }

            node.Attributes = (node.Attributes & ~SettableAttributes) | attributes;
        });
    }

    public void Move(string sourcePath, string destinationPath) => Rename(sourcePath, destinationPath, null);

    public void MoveToQuarantine(string sourcePath, string destinationPath, FileAttributes expectedAttributes, FileObjectIdentity? expectedIdentity = null, bool requireEmpty = false) => Rename(sourcePath, destinationPath, expectedAttributes, expectedIdentity, requireEmpty);

    public void MoveFromQuarantine(string sourcePath, string destinationPath, FileAttributes expectedAttributes, FileObjectIdentity expectedIdentity) =>
        Rename(sourcePath, destinationPath, expectedAttributes, expectedIdentity, restore: true);

    private void Rename(string sourcePath, string destinationPath, FileAttributes? expectedAttributes,
        FileObjectIdentity? expectedIdentity = null, bool requireEmpty = false, bool restore = false)
    {
        var quarantineSource = expectedAttributes.HasValue;
        ArgumentNullException.ThrowIfNull(destinationPath);
        Mutate(FakeFileSystemOperation.Move, MutationKind.Move, sourcePath, destinationPath, source =>
        {
            var destination = restore ? ParseSource(destinationPath) : FakePath.Parse(destinationPath, nameof(destinationPath));

            // S-12: no link is ever passed by a mutation, so the volumes are the literal roots; checked before anything else.
            if (!string.Equals(source.Root, destination.Root, StringComparison.OrdinalIgnoreCase))
            {
                throw Error(IoErrorKind.CrossVolume, source, $"Destination '{destination}' is on another volume.");
            }

            // As Platform: destination literally inside the source (segment-wise, ignore case) — InvalidPath before anything
            // is resolved. The same path (a case-only rename) is not inside.
            if (!source.IsRoot
                && destination.Segments.Count > source.Segments.Count
                && source.Segments.Select((s, i) => s.Equals(destination.Segments[i], StringComparison.OrdinalIgnoreCase)).All(x => x))
            {
                throw Error(IoErrorKind.InvalidPath, destination, "Destination is inside the source.");
            }

            // Both paths: no reparse point in intermediate segments (ADR-009 p.3).
            // PhysicalTarget (the source) is recorded only when both paths resolved.
            var sourceLocation = ResolveForChange(source, track: false);
            var destinationLocation = ResolveForChange(destination, track: false);
            _physicalTarget = sourceLocation.PhysicalPath;
            var node = sourceLocation.Entry ?? throw Error(IoErrorKind.NotFound, source);

            if (source.IsRoot)
            {
                throw Error(IoErrorKind.AccessDenied, source, "A volume root cannot be moved.");
            }

            var destinationParent = destinationLocation.Parent ?? throw Error(IoErrorKind.AlreadyExists, destination);
            if (destinationLocation.Entry is not null && (quarantineSource || !ReferenceEquals(destinationLocation.Entry, node)))
            {
                throw Error(IoErrorKind.AlreadyExists, destination);
            }

            if (node.Denied)
            {
                throw Error(IoErrorKind.AccessDenied, source);
            }

            if (requireEmpty && (!node.IsDirectory || node.Reparse is not null || node.Children.Count > 0))
            {
                throw Error(IoErrorKind.WrongEntryType, source);
            }

            if (expectedIdentity is not null && expectedIdentity != new FileObjectIdentity(
                VolumeSerial(sourceLocation.PhysicalPath), node.FileId, node.HardLinkCount))
            {
                throw Error(IoErrorKind.WrongEntryType, source, "Source identity changed after planning.");
            }

            if (expectedAttributes is { } expected && !FileSystemEntry.SameKind(node.Attributes, expected))
            {
                throw Error(IoErrorKind.WrongEntryType, source, "Source kind changed after planning.");
            }

            if (AnyBusy(node))
            {
                throw Error(IoErrorKind.Busy, source);
            }

            if (IsSelfOrAncestor(node, destinationParent))
            {
                throw Error(IoErrorKind.InvalidPath, destination, "Destination is inside the source.");
            }

            Detach(node);
            if (!string.Equals(node.Name, destination.LastSegment, StringComparison.OrdinalIgnoreCase))
            {
                node.ShortName = null; // NTFS drops the old 8.3 alias on rename.
            }

            node.Name = destination.LastSegment;
            Attach(destinationParent, node);
        }, quarantineSource: quarantineSource);
    }

    public void DeleteFile(string path) =>
        Mutate(FakeFileSystemOperation.DeleteFile, MutationKind.DeleteFile, path, null, parsed =>
        {
            var node = ResolveForChange(parsed).Entry ?? throw Error(IoErrorKind.NotFound, parsed);
            if (node.IsDirectory || node.Reparse is not null)
            {
                throw Error(IoErrorKind.WrongEntryType, parsed, "Not a regular file.");
            }

            RequireChangeable(node, parsed);
            if (node.Attributes.HasFlag(FileAttributes.ReadOnly))
            {
                throw Error(IoErrorKind.AccessDenied, parsed, "The file is read-only.");
            }

            Detach(node);
        });

    public void DeleteEmptyDirectory(string path) =>
        Mutate(FakeFileSystemOperation.DeleteEmptyDirectory, MutationKind.DeleteEmptyDirectory, path, null, parsed =>
        {
            var node = ResolveForChange(parsed).Entry ?? throw Error(IoErrorKind.NotFound, parsed);
            if (!node.IsDirectory || node.Reparse is not null)
            {
                throw Error(IoErrorKind.WrongEntryType, parsed, "Not a plain directory.");
            }

            if (parsed.IsRoot)
            {
                throw Error(IoErrorKind.AccessDenied, parsed, "A volume root cannot be deleted.");
            }

            RequireChangeable(node, parsed);
            if (node.Attributes.HasFlag(FileAttributes.ReadOnly))
            {
                throw Error(IoErrorKind.AccessDenied, parsed, "The directory is read-only.");
            }

            if (node.Children.Count > 0)
            {
                throw Error(IoErrorKind.DirectoryNotEmpty, parsed);
            }

            Detach(node);
        });

    public void DeleteReparsePoint(string path) =>
        Mutate(FakeFileSystemOperation.DeleteReparsePoint, MutationKind.DeleteReparsePoint, path, null, parsed =>
        {
            var node = ResolveForChange(parsed).Entry ?? throw Error(IoErrorKind.NotFound, parsed);
            if (node.Reparse is null)
            {
                throw Error(IoErrorKind.WrongEntryType, parsed, "Not a reparse point.");
            }

            RequireChangeable(node, parsed);
            if (node.Attributes.HasFlag(FileAttributes.ReadOnly))
            {
                // As DeleteFile/RemoveDirectory on a read-only link; the attribute is not cleared here (R1-2, Р-7).
                throw Error(IoErrorKind.AccessDenied, parsed, "The link is read-only.");
            }

            if (node.Children.Count > 0)
            {
                // MountPoint/Other directories with own children: removing the link would drop content.
                throw Error(IoErrorKind.DirectoryNotEmpty, parsed);
            }

            // Only the link node goes away; its target is a different node and is not touched (S-13, FR-22).
            Detach(node);
        });

    public void WriteAllBytesAtomic(string path, ReadOnlyMemory<byte> content) =>
        Mutate(null, MutationKind.WriteFileAtomic, path, null, parsed =>
        {
            if (parsed.IsRoot)
            {
                throw Error(IoErrorKind.WrongEntryType, parsed);
            }

            var location = ResolveForChange(parsed);
            var parent = location.Parent!;
            var target = location.Entry;
            if (target is not null)
            {
                RequireWritableFile(target, parsed);
            }

            var tempName = parsed.LastSegment + ".tmp";
            var tempPath = parsed.Parent().Child(tempName);
            if (tempName.Length > FakePath.MaxSegmentLength || tempPath.ToString().Length > FakePath.MaxPathLength)
            {
                throw Error(IoErrorKind.InvalidPath, tempPath);
            }

            parent.Children.TryGetValue(tempName, out var temp);
            if (temp is not null)
            {
                RequireWritableFile(temp, tempPath);
                RequireSingleName(temp, tempPath);
            }

            // Step 1: write and flush "<path>.tmp".
            Count(FakeFileSystemOperation.AtomicWriteTemp);
            ThrowIfFault(FakeFileSystemOperation.AtomicWriteTemp, parsed);
            if (temp is null)
            {
                temp = new Node(tempName, isDirectory: false, Now());
                Attach(parent, temp);
            }

            temp.Content = content.ToArray();
            temp.DeclaredLength = 0;
            temp.LastWriteTimeUtc = Now();

            // Step 2: atomic replace. A fault here leaves the original intact and the .tmp in place.
            Count(FakeFileSystemOperation.AtomicReplace);
            ThrowIfFault(FakeFileSystemOperation.AtomicReplace, parsed);
            Detach(temp);
            if (target is null)
            {
                temp.Name = parsed.LastSegment;
                Attach(parent, temp);
            }
            else
            {
                target.Content = temp.Content;
                target.DeclaredLength = 0;
                target.LastWriteTimeUtc = Now();
            }
        });

    public void AppendLine(string path, string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (line.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            throw new ArgumentException("A line must not contain '\\r' or '\\n'.", nameof(line));
        }

        Mutate(FakeFileSystemOperation.AppendLine, MutationKind.AppendLine, path, null, parsed =>
        {
            if (parsed.IsRoot)
            {
                throw Error(IoErrorKind.WrongEntryType, parsed);
            }

            var location = ResolveForChange(parsed);
            var node = location.Entry;
            if (node is null)
            {
                node = new Node(parsed.LastSegment, isDirectory: false, Now()) { Content = [] };
                Attach(location.Parent!, node);
            }
            else
            {
                RequireWritableFile(node, parsed);
                RequireSingleName(node, parsed);
            }

            var existing = node.Content
                ?? throw new InvalidOperationException($"Setup: '{parsed}' was added by size only and has no content.");
            node.Content = [.. existing, .. Encoding.UTF8.GetBytes(line + "\n")];
            node.LastWriteTimeUtc = Now();
        }, followUp: MutationKind.FlushToDisk);
    }

    // ---- internals ----

    private void CreateDirectoryCore(FakePath path) => CreateDirectoryCore(path, track: true);

    /// <summary>Creates path and missing parents; only the requested path (track) becomes the PhysicalTarget. Caller holds the lock.</summary>
    private void CreateDirectoryCore(FakePath path, bool track)
    {
        if (path.IsRoot)
        {
            if (!_roots.ContainsKey(path.Root))
            {
                throw Error(IoErrorKind.NotFound, path, "The volume does not exist.");
            }

            if (track)
            {
                _physicalTarget = path.Root;
            }

            return;
        }

        // Change mode: an existing intermediate reparse point is LinkInPath, never NotFound, so it is never "created over".
        TryResolve(path, ResolveMode.Change, out var error);
        if (error == IoErrorKind.NotFound)
        {
            CreateDirectoryCore(path.Parent(), track: false);
        }

        var location = ResolveForChange(path, track);
        if (location.Entry is { } existing)
        {
            if (existing.Reparse is not null)
            {
                throw Error(IoErrorKind.WrongEntryType, path, "A reparse point exists with this name.");
            }

            if (!existing.IsDirectory)
            {
                // The requested path: AlreadyExists. A file as an intermediate segment: the path does not exist (as Platform, F-003).
                throw track
                    ? Error(IoErrorKind.AlreadyExists, path, "A file with this name exists.")
                    : Error(IoErrorKind.NotFound, path, "A segment of the path is a file.");
            }

            return;
        }

        Attach(location.Parent!, new Node(path.LastSegment, isDirectory: true, Now()));
    }

    private static void RequireChangeable(Node node, FakePath path)
    {
        if (node.Denied)
        {
            throw Error(IoErrorKind.AccessDenied, path);
        }

        if (node.Busy)
        {
            throw Error(IoErrorKind.Busy, path);
        }
    }

    private static void RequireWritableFile(Node node, FakePath path)
    {
        if (node.IsDirectory || node.Reparse is not null)
        {
            throw Error(IoErrorKind.WrongEntryType, path, "Not a regular file.");
        }

        RequireChangeable(node, path);
        if (node.Attributes.HasFlag(FileAttributes.ReadOnly))
        {
            throw Error(IoErrorKind.AccessDenied, path, "The file is read-only.");
        }
    }

    /// <summary>Mirrors the real FS (BUG-M1-01): a file with several hard links is never written through.</summary>
    private static void RequireSingleName(Node node, FakePath path)
    {
        if (node.HardLinkCount > 1)
        {
            throw Error(IoErrorKind.WrongEntryType, path, "A file with several hard links.");
        }
    }

    /// <summary>Directory that may be listed (exists, plain directory, accessible), with its display path. Caller holds the lock.</summary>
    private (Node Node, string Display) ListableDirectory(FakePath path, bool quarantineSource = false)
    {
        var node = (quarantineSource ? ResolveForChange(path, track: false) : Resolve(path)).Entry ?? throw Error(IoErrorKind.NotFound, path);
        if (!node.IsDirectory || node.Reparse is not null)
        {
            throw Error(IoErrorKind.WrongEntryType, path, "Not a plain directory.");
        }

        return node.Denied ? throw Error(IoErrorKind.AccessDenied, path) : (node, EntryPath(path, node));
    }

    private static List<FileSystemEntry> Children(Node node, string display) =>
        [.. node.Children.Values
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(c => ToEntry(c, Join(display, c.Name)))];

    private IEnumerable<FileSystemEntry> Walk(string path, FakePath? parsedPath)
    {
        var stack = new Stack<(Node Node, string Path)>();
        lock (_gate)
        {
            Count(FakeFileSystemOperation.EnumerateRecursive);
            var parsed = parsedPath ?? FakePath.Parse(path);
            ThrowIfFault(FakeFileSystemOperation.EnumerateRecursive, parsed);
            var (root, display) = ListableDirectory(parsed);
            PushChildren(stack, root, display);
        }

        while (stack.Count > 0)
        {
            var (node, nodePath) = stack.Pop();
            FileSystemEntry entry;
            lock (_gate)
            {
                if (node.IsDirectory && node.Reparse is null)
                {
                    var contentError = ContentError(node, nodePath);
                    entry = ToEntry(node, nodePath, contentError);
                    if (contentError is null)
                    {
                        PushChildren(stack, node, nodePath);
                    }
                }
                else
                {
                    // Files and every reparse point: yielded once, never descended into (FR-7, S-13).
                    entry = ToEntry(node, nodePath);
                }
            }

            yield return entry;
        }
    }

    /// <summary>Why the directory's contents cannot be listed during the recursive walk, or null. Caller holds the lock.</summary>
    private IoErrorKind? ContentError(Node node, string nodePath)
    {
        if (!IsAttached(node))
        {
            return IoErrorKind.NotFound;
        }

        if (node.Denied)
        {
            return IoErrorKind.AccessDenied;
        }

        return TryTakeFault(FakeFileSystemOperation.EnumerateDirectory, nodePath, out var kind) ? kind : null;
    }

    private static void PushChildren(Stack<(Node Node, string Path)> stack, Node node, string display)
    {
        foreach (var child in node.Children.Values.OrderByDescending(c => c.Name, StringComparer.OrdinalIgnoreCase))
        {
            stack.Push((child, Join(display, child.Name)));
        }
    }

    private void Mutate(
        FakeFileSystemOperation? operation,
        MutationKind kind,
        string path,
        string? detail,
        Action<FakePath> body,
        MutationKind? followUp = null,
        bool quarantineSource = false)
    {
        ArgumentNullException.ThrowIfNull(path);
        Notify(operation ?? FakeFileSystemOperation.AtomicWriteTemp, path);
        lock (_gate)
        {
            if (operation is { } op)
            {
                Count(op);
            }

            _physicalTarget = null;
            try
            {
                var parsed = quarantineSource ? ParseSource(path) : FakePath.Parse(path);
                if (operation is { } faultOp)
                {
                    ThrowIfFault(faultOp, parsed);
                }

                body(parsed);
            }
            catch (SystemIoException e)
            {
                Log.Record(kind, path, null, detail, e.Kind, _physicalTarget);
                throw;
            }

            Log.Record(kind, path, null, detail, physicalTarget: _physicalTarget);
            if (followUp is { } next)
            {
                Log.Record(next, path, physicalTarget: _physicalTarget);
            }
        }
    }

    private void Notify(FakeFileSystemOperation operation, string path) => OnOperation?.Invoke(operation, path);

    private void Count(FakeFileSystemOperation operation) =>
        _calls[operation] = _calls.GetValueOrDefault(operation) + 1;

    private void ThrowIfFault(FakeFileSystemOperation operation, FakePath path)
    {
        if (TryTakeFault(operation, path.ToString(), out var kind))
        {
            throw Error(kind, path, "Injected fault.");
        }
    }

    private bool TryTakeFault(FakeFileSystemOperation operation, string path, out IoErrorKind kind)
    {
        var key = FaultKey(operation, path);
        if (!_faults.TryGetValue(key, out var fault))
        {
            kind = default;
            return false;
        }

        if (fault.Remaining <= 1)
        {
            _faults.Remove(key);
        }
        else
        {
            _faults[key] = (fault.Kind, fault.Remaining - 1);
        }

        kind = fault.Kind;
        return true;
    }

    private static string FaultKey(FakeFileSystemOperation operation, string path) => $"{operation}|{path}";

    private DateTimeOffset Now() => _time.GetUtcNow();
}
