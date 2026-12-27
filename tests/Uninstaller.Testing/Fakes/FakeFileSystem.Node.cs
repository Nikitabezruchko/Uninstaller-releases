using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

public sealed partial class FakeFileSystem
{
    /// <summary>Hop limit for intermediate links, as in Windows (63 reparse hops).</summary>
    private const int MaxLinkHops = 63;

    private readonly Dictionary<string, Node> _roots = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Physical object of the mutation in progress, for <see cref="Mutation.PhysicalTarget"/>; reset by Mutate.</summary>
    private string? _physicalTarget;

    /// <summary>How intermediate segments are treated (ADR-009 p.3).</summary>
    private enum ResolveMode
    {
        /// <summary>Queries: intermediate Junction/SymbolicLink are followed as by the OS; MountPoint/Other are passed as folders.</summary>
        Query,

        /// <summary>Mutations: any intermediate reparse point — LinkInPath; nothing is followed.</summary>
        Change,
    }

    /// <summary>
    /// Resolves the parent of the last segment and looks up the last segment WITHOUT following it. Intermediate segments are
    /// followed (Query) or must not be reparse points (Change). On failure <paramref name="error"/> is set.
    /// Order per segment: denied directory — AccessDenied; missing — NotFound; reparse point (Change) — LinkInPath.
    /// Caller holds the lock.
    /// </summary>
    private Location TryResolve(FakePath path, ResolveMode mode, out IoErrorKind? error)
    {
        var root = path.Root;
        var remaining = path.Segments.ToList();
        var physical = new List<string>();
        var hops = 0;

        while (true)
        {
            physical.Clear();
            if (!_roots.TryGetValue(root, out var node))
            {
                error = IoErrorKind.NotFound;
                return default;
            }

            if (remaining.Count == 0)
            {
                error = null;
                return new Location(null, node, root);
            }

            var restarted = false;
            for (var i = 0; i < remaining.Count - 1; i++)
            {
                if (node.Denied)
                {
                    error = IoErrorKind.AccessDenied;
                    return default;
                }

                var child = Lookup(node, remaining[i]);
                if (child is null)
                {
                    error = IoErrorKind.NotFound;
                    return default;
                }

                if (mode == ResolveMode.Change && child.Reparse is not null)
                {
                    error = IoErrorKind.LinkInPath;
                    return default;
                }

                if (child.IsFollowedLink)
                {
                    if (++hops > MaxLinkHops)
                    {
                        error = IoErrorKind.Other;
                        return default;
                    }

                    var target = ResolveLinkTarget(child.Reparse!.Target!, root, physical);
                    if (target is null)
                    {
                        error = IoErrorKind.NotFound;
                        return default;
                    }

                    root = target.Root;
                    remaining = [.. target.Segments, .. remaining.Skip(i + 1)];
                    restarted = true;
                    break;
                }

                if (!child.IsDirectory)
                {
                    error = IoErrorKind.NotFound;
                    return default;
                }

                node = child;
                physical.Add(child.Name);
            }

            if (restarted)
            {
                // Links are only followed while segments remain, so "remaining" is never empty here.
                continue;
            }

            if (node.Denied)
            {
                error = IoErrorKind.AccessDenied;
                return default;
            }

            error = null;
            var entry = Lookup(node, remaining[^1]);
            physical.Add(entry?.Name ?? remaining[^1]);
            return new Location(node, entry, FakePath.Combine(root, physical));
        }
    }

    /// <summary>Query resolution, throwing the error. Caller holds the lock.</summary>
    private Location Resolve(FakePath path)
    {
        var location = TryResolve(path, ResolveMode.Query, out var error);
        return error is { } kind ? throw Error(kind, path) : location;
    }

    /// <summary>
    /// Mutation resolution (no reparse point in intermediate segments), throwing the error. When <paramref name="track"/>,
    /// the resolved object becomes the PhysicalTarget of the mutation in progress. Caller holds the lock.
    /// </summary>
    private Location ResolveForChange(FakePath path, bool track = true)
    {
        var location = TryResolve(path, ResolveMode.Change, out var error);
        if (error is { } kind)
        {
            throw Error(kind, path);
        }

        if (track)
        {
            _physicalTarget = location.PhysicalPath;
        }

        return location;
    }

    /// <summary>Absolute target as a path, or null if it cannot be parsed (treated as dangling).</summary>
    private static FakePath? ResolveLinkTarget(string target, string linkRoot, List<string> linkParentSegments)
    {
        if (IsAbsolute(target))
        {
            try
            {
                return FakePath.ParseSetup(target);
            }
            catch (ArgumentException)
            {
                return null;
            }
            catch (SystemIoException)
            {
                return null;
            }
        }

        var segments = new List<string>(linkParentSegments);
        foreach (var part in target.Split('\\'))
        {
            switch (part)
            {
                case "" or ".":
                    break;
                case "..":
                    if (segments.Count > 0)
                    {
                        segments.RemoveAt(segments.Count - 1);
                    }

                    break;
                default:
                    segments.Add(part);
                    break;
            }
        }

        return FakePath.FromParts(linkRoot, segments);
    }

    private static bool IsAbsolute(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal)
        || (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\');

    /// <summary>Child by long name, then by 8.3 short name (Windows accepts both). Case-insensitive.</summary>
    private static Node? Lookup(Node directory, string name)
    {
        if (directory.Children.TryGetValue(name, out var child))
        {
            return child;
        }

        foreach (var candidate in directory.Children.Values)
        {
            if (candidate.ShortName is not null && candidate.ShortName.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>True if the node is still reachable from its root (not deleted or detached).</summary>
    private bool IsAttached(Node node)
    {
        while (node.Parent is { } parent)
        {
            if (!parent.Children.TryGetValue(node.Name, out var same) || !ReferenceEquals(same, node))
            {
                return false;
            }

            node = parent;
        }

        return _roots.TryGetValue(node.Name, out var root) && ReferenceEquals(root, node);
    }

    private static bool AnyBusy(Node node) =>
        node.Busy || (node.IsDirectory && node.Reparse is null && node.Children.Values.Any(AnyBusy));

    private static bool IsSelfOrAncestor(Node candidate, Node node)
    {
        for (Node? current = node; current is not null; current = current.Parent)
        {
            if (ReferenceEquals(current, candidate))
            {
                return true;
            }
        }

        return false;
    }

    private static void Detach(Node node)
    {
        node.Parent?.Children.Remove(node.Name);
        node.Parent = null;
    }

    private static void Attach(Node parent, Node child)
    {
        child.Parent = parent;
        parent.Children[child.Name] = child;
    }

    private static string Join(string directory, string name) =>
        directory.EndsWith('\\') ? directory + name : directory + "\\" + name;

    /// <summary>Entry path: input parent (root + segments as passed) + stored name of the entry.</summary>
    private static string EntryPath(FakePath input, Node entry) =>
        input.IsRoot ? input.Root : Join(input.Parent().ToString(), entry.Name);

    private static FileSystemEntry ToEntry(Node node, string path, IoErrorKind? contentError = null)
    {
        var attributes = node.Attributes == 0 ? FileAttributes.Normal : node.Attributes;
        var length = node.IsDirectory || node.Reparse is not null ? 0 : node.Length;
        return new FileSystemEntry(
            path, node.Name, node.IsDirectory, attributes, length, node.CreationTimeUtc, node.LastWriteTimeUtc, node.Reparse, contentError);
    }

    private static SystemIoException Error(IoErrorKind kind, FakePath path, string? message = null) =>
        new(kind, path.ToString(), message);

    /// <param name="PhysicalPath">Root + stored names of the resolved parent chain + the last segment (stored name if it exists).</param>
    private readonly record struct Location(Node? Parent, Node? Entry, string PhysicalPath);

    private sealed class Node
    {
        private static long s_nextFileId;

        public Node(string name, bool isDirectory, DateTimeOffset now)
        {
            Name = name;
            IsDirectory = isDirectory;
            Attributes = isDirectory ? FileAttributes.Directory : FileAttributes.Archive;
            CreationTimeUtc = now;
            LastWriteTimeUtc = now;
        }

        public string Name { get; set; }

        public Node? Parent { get; set; }

        public bool IsDirectory { get; }

        /// <summary>Includes Directory and ReparsePoint flags of the entry itself.</summary>
        public FileAttributes Attributes { get; set; }

        /// <summary>Null for directories and for files declared by size only.</summary>
        public byte[]? Content { get; set; }

        public long DeclaredLength { get; set; }

        public long Length => Content?.LongLength ?? DeclaredLength;

        public DateTimeOffset CreationTimeUtc { get; set; }

        public DateTimeOffset LastWriteTimeUtc { get; set; }

        public ReparsePointInfo? Reparse { get; set; }

        /// <summary>Junction or symbolic link with a target: followed when it is an intermediate segment.</summary>
        public bool IsFollowedLink =>
            Reparse is { Kind: ReparsePointKind.Junction or ReparsePointKind.SymbolicLink, Target: not null };

        public string? ShortName { get; set; }

        public bool Busy { get; set; }

        public bool BlockReads { get; set; }

        public bool Denied { get; set; }

        /// <summary>Set by Create(New)ProtectedDirectory; non-null means "only SYSTEM/Administrators can write".</summary>
        public FakeDirectorySecurity? Security { get; set; }

        public string OwnerSid { get; set; } = AdministratorsSid;

        /// <summary>An explicit allow-write entry for Users (setup GrantUsersWrite); survives CreateProtectedDirectory of a parent.</summary>
        public bool ExplicitUsersWrite { get; set; }

        public int HardLinkCount { get; set; } = 1;

        /// <summary>Unique per node; hard links made by <see cref="ShareIdentity"/> share it.</summary>
        public UInt128 FileId { get; set; } = (UInt128)(ulong)Interlocked.Increment(ref s_nextFileId);

        /// <summary>Case-insensitive, except in a directory with the per-directory case-sensitivity flag (WSL, F-003 FR-28).</summary>
        public Dictionary<string, Node> Children { get; private set; } = new(StringComparer.OrdinalIgnoreCase);

        public void MakeCaseSensitive() => Children = new Dictionary<string, Node>(Children, StringComparer.Ordinal);
    }
}
