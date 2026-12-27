using System.Text;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

/// <summary>
/// Declarative world setup (FR-24). Not logged. Parents are auto-created as plain directories; a junction or symbolic link
/// as a parent is a setup error (links are not followed here). Setup errors throw <see cref="InvalidOperationException"/>.
/// </summary>
public sealed partial class FakeFileSystem
{
    /// <summary>Simulates a replacement by another process without recording a mutation by the application.</summary>
    public FakeFileSystem ReplaceFileWithDirectory(string path)
    {
        var parsed = FakePath.ParseSetup(path);
        lock (_gate)
        {
            var node = SetupFind(parsed) ?? throw new InvalidOperationException($"Setup: '{parsed}' does not exist.");
            if (node.IsDirectory || node.Reparse is not null)
            {
                throw new InvalidOperationException($"Setup: '{parsed}' is not a file.");
            }

            Detach(node);
            EnsureDirectory(parsed);
        }

        return this;
    }

    /// <summary>Setup (not logged): another process (a native uninstaller) removed the entry with everything inside.</summary>
    public FakeFileSystem RemoveByAnotherProcess(string path)
    {
        var parsed = FakePath.ParseSetup(path);
        lock (_gate)
        {
            Detach(SetupFind(parsed) ?? throw new InvalidOperationException($"Setup: '{parsed}' does not exist."));
        }

        return this;
    }

    /// <summary>Adds a directory (a volume root such as "D:\" is allowed); an existing directory gets the extra attributes.</summary>
    public FakeFileSystem AddDirectory(string path, FileAttributes extraAttributes = 0)
    {
        var parsed = FakePath.ParseSetup(path);
        lock (_gate)
        {
            var node = EnsureDirectory(parsed);
            node.Attributes |= extraAttributes & ~(FileAttributes.Directory | FileAttributes.ReparsePoint);
        }

        return this;
    }

    /// <summary>Setup (not logged): a directory with the per-directory case-sensitivity flag (WSL, FR-28). Its children are
    /// looked up with ordinal (case-sensitive) comparison; everything else unchanged.</summary>
    public FakeFileSystem AddCaseSensitiveDirectory(string path)
    {
        var parsed = FakePath.ParseSetup(path);
        lock (_gate)
        {
            EnsureDirectory(parsed).MakeCaseSensitive();
        }

        return this;
    }

    /// <summary>Adds or overwrites a file with UTF-8 (no BOM) content.</summary>
    public FakeFileSystem AddFile(string path, string content = "")
    {
        ArgumentNullException.ThrowIfNull(content);
        return AddFile(path, Encoding.UTF8.GetBytes(content));
    }

    /// <summary>Adds or overwrites a file with the given content (copied).</summary>
    public FakeFileSystem AddFile(string path, byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var parsed = FakePath.ParseSetup(path);
        lock (_gate)
        {
            var node = EnsureFile(parsed);
            node.Content = [.. content];
            node.DeclaredLength = 0;
        }

        return this;
    }

    /// <summary>Adds a file of the given size without content; ReadAllBytes/AppendLine on it throw InvalidOperationException.</summary>
    public FakeFileSystem AddSizedFile(string path, long length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        var parsed = FakePath.ParseSetup(path);
        lock (_gate)
        {
            var node = EnsureFile(parsed);
            node.Content = null;
            node.DeclaredLength = length;
        }

        return this;
    }

    /// <summary>Adds a directory junction to an absolute target (which may be outside the world or missing).</summary>
    public FakeFileSystem AddJunction(string path, string target)
    {
        var parsedTarget = FakePath.ParseSetup(target, nameof(target));
        return AddReparsePoint(path, new ReparsePointInfo(ReparsePointKind.Junction, ReparsePointInfo.MountPointTag, parsedTarget.ToString()), isDirectory: true);
    }

    /// <summary>Adds a symbolic link; target is stored as given (absolute, or relative to the link's parent).</summary>
    public FakeFileSystem AddSymbolicLink(string path, string target, bool isDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(target);
        return AddReparsePoint(path, new ReparsePointInfo(ReparsePointKind.SymbolicLink, ReparsePointInfo.SymbolicLinkTag, target), isDirectory);
    }

    /// <summary>Adds a reparse point of any kind. MountPoint/Other directories may have own children (added under them).</summary>
    public FakeFileSystem AddReparsePoint(string path, ReparsePointInfo info, bool isDirectory)
    {
        ArgumentNullException.ThrowIfNull(info);
        var parsed = FakePath.ParseSetup(path);
        if (parsed.IsRoot)
        {
            throw new InvalidOperationException("Setup: a volume root cannot be a reparse point.");
        }

        lock (_gate)
        {
            var parent = EnsureDirectory(parsed.Parent());
            if (parent.Children.ContainsKey(parsed.LastSegment))
            {
                throw new InvalidOperationException($"Setup: '{parsed}' already exists.");
            }

            var node = new Node(parsed.LastSegment, isDirectory, Now())
            {
                Reparse = info,
            };
            node.Attributes = (isDirectory ? FileAttributes.Directory : FileAttributes.Archive) | FileAttributes.ReparsePoint;
            Attach(parent, node);
        }

        return this;
    }

    /// <summary>
    /// Replaces an existing directory (with its whole subtree) by a junction to target — models a race by another process
    /// between a check and an action (S-14). Not logged.
    /// </summary>
    public FakeFileSystem ReplaceWithJunction(string path, string target)
    {
        var parsed = FakePath.ParseSetup(path);
        var parsedTarget = FakePath.ParseSetup(target, nameof(target));
        lock (_gate)
        {
            var node = SetupFind(parsed) ?? throw new InvalidOperationException($"Setup: '{parsed}' does not exist.");
            if (parsed.IsRoot || !node.IsDirectory || node.Reparse is not null)
            {
                throw new InvalidOperationException($"Setup: '{parsed}' is not a plain directory below a volume root.");
            }

            var parent = node.Parent!;
            Detach(node);
            var link = new Node(node.Name, isDirectory: true, Now())
            {
                Reparse = new ReparsePointInfo(ReparsePointKind.Junction, ReparsePointInfo.MountPointTag, parsedTarget.ToString()),
            };
            link.Attributes = FileAttributes.Directory | FileAttributes.ReparsePoint;
            Attach(parent, link);
        }

        return this;
    }

    /// <summary>Sets the 8.3 alias of the last segment of an existing entry.</summary>
    public FakeFileSystem AddShortName(string longPath, string shortName)
    {
        ArgumentException.ThrowIfNullOrEmpty(shortName);
        if (shortName.Contains('\\', StringComparison.Ordinal))
        {
            throw new ArgumentException("A short name is a single segment.", nameof(shortName));
        }

        return Configure(longPath, node => node.ShortName = shortName);
    }

    public FakeFileSystem SetTimes(string path, DateTimeOffset creationUtc, DateTimeOffset lastWriteUtc) =>
        Configure(path, node =>
        {
            node.CreationTimeUtc = creationUtc;
            node.LastWriteTimeUtc = lastWriteUtc;
        });

    /// <summary>Marks a file or directory as in use: mutations fail with Busy; reads too when blockReads.</summary>
    public FakeFileSystem MarkBusy(string path, bool blockReads = false) =>
        Configure(path, node =>
        {
            node.Busy = true;
            node.BlockReads = blockReads;
        });

    public FakeFileSystem ReleaseBusy(string path) =>
        Configure(path, node =>
        {
            node.Busy = false;
            node.BlockReads = false;
        });

    /// <summary>Owner of the entry itself (default: Administrators). Not logged.</summary>
    public FakeFileSystem SetOwner(string path, string ownerSid)
    {
        ArgumentException.ThrowIfNullOrEmpty(ownerSid);
        return Configure(path, node => node.OwnerSid = ownerSid);
    }

    /// <summary>Number of names of a file (default 1): models a hard link to another program's file. Not logged.</summary>
    public FakeFileSystem SetHardLinkCount(string path, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        return Configure(path, node => node.HardLinkCount = count);
    }

    /// <summary>Setup (not logged): the directory as CreateProtectedDirectory leaves it — owner Administrators, protected DACL.</summary>
    public FakeFileSystem SetProtected(string path, bool grantUsersRead = false) =>
        Configure(path, node =>
        {
            if (!node.IsDirectory || node.Reparse is not null)
            {
                throw new InvalidOperationException($"Setup: '{path}' is not a plain directory.");
            }

            Protect(node, grantUsersRead);
        });

    /// <summary>Setup (not logged): an explicit allow-write entry for Users on the entry itself. It survives a fix of the
    /// parent's ACL (only inherited entries are replaced), so the entry stays writable by non-administrators.</summary>
    public FakeFileSystem GrantUsersWrite(string path) => Configure(path, node => node.ExplicitUsersWrite = true);

    /// <summary>Models a hard link: <paramref name="path"/> gets the file ID of <paramref name="existingFile"/> and both get
    /// <paramref name="linkCount"/> names (content is not shared). Not logged.</summary>
    public FakeFileSystem ShareIdentity(string path, string existingFile, int linkCount = 2)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(linkCount, 2);
        UInt128 id = 0;
        Configure(existingFile, node =>
        {
            id = node.FileId;
            node.HardLinkCount = linkCount;
        });
        return Configure(path, node =>
        {
            node.FileId = id;
            node.HardLinkCount = linkCount;
        });
    }

    /// <summary>The entry stays visible in its parent; its contents, everything inside and any change of it — AccessDenied.</summary>
    public FakeFileSystem DenyAccess(string path) => Configure(path, node => node.Denied = true);

    /// <summary>The next <paramref name="times"/> calls of <paramref name="operation"/> for this path throw <paramref name="kind"/>
    /// before any change (mutations are logged with Failure). Path comparison is case-insensitive. For the recursive walk,
    /// an EnumerateDirectory fault on a subdirectory makes it yielded with ContentError.</summary>
    public void InjectFault(FakeFileSystemOperation operation, string path, IoErrorKind kind, int times = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(times);
        var parsed = FakePath.ParseSetup(path);
        lock (_gate)
        {
            _faults[FaultKey(operation, parsed.ToString())] = (kind, times);
        }
    }

    /// <summary>All calls of the operation, failed ones included.</summary>
    public int CallCount(FakeFileSystemOperation operation)
    {
        lock (_gate)
        {
            return _calls.GetValueOrDefault(operation);
        }
    }

    /// <summary>Security recorded by CreateProtectedDirectory; null if never protected (inherited ACL) or missing.</summary>
    public FakeDirectorySecurity? GetSecurity(string path)
    {
        var parsed = FakePath.ParseSetup(path);
        lock (_gate)
        {
            var location = TryResolve(parsed, ResolveMode.Query, out var error);
            return error is null ? location.Entry?.Security : null;
        }
    }

    private FakeFileSystem Configure(string path, Action<Node> configure)
    {
        var parsed = FakePath.ParseSetup(path);
        lock (_gate)
        {
            configure(SetupFind(parsed) ?? throw new InvalidOperationException($"Setup: '{parsed}' does not exist."));
        }

        return this;
    }

    private Node? SetupFind(FakePath path)
    {
        if (!_roots.TryGetValue(path.Root, out var node))
        {
            return null;
        }

        foreach (var segment in path.Segments)
        {
            EnsureSetupParent(node, path);
            if (!node.Children.TryGetValue(segment, out var child))
            {
                return null;
            }

            node = child;
        }

        return node;
    }

    private Node EnsureDirectory(FakePath path)
    {
        if (!_roots.TryGetValue(path.Root, out var node))
        {
            node = new Node(path.Root, isDirectory: true, Now());
            _roots[path.Root] = node;
        }

        foreach (var segment in path.Segments)
        {
            EnsureSetupParent(node, path);
            if (!node.Children.TryGetValue(segment, out var child))
            {
                child = new Node(segment, isDirectory: true, Now());
                Attach(node, child);
            }

            node = child;
        }

        if (!node.IsDirectory || node.IsFollowedLink)
        {
            throw new InvalidOperationException($"Setup: '{path}' exists and is not a plain directory.");
        }

        return node;
    }

    private Node EnsureFile(FakePath path)
    {
        if (path.IsRoot)
        {
            throw new InvalidOperationException("Setup: a volume root cannot be a file.");
        }

        var parent = EnsureDirectory(path.Parent());
        if (parent.Children.TryGetValue(path.LastSegment, out var existing))
        {
            return existing.IsDirectory || existing.Reparse is not null
                ? throw new InvalidOperationException($"Setup: '{path}' exists and is not a regular file.")
                : existing;
        }

        var node = new Node(path.LastSegment, isDirectory: false, Now());
        Attach(parent, node);
        return node;
    }

    private static void EnsureSetupParent(Node node, FakePath path)
    {
        if (!node.IsDirectory || node.IsFollowedLink)
        {
            throw new InvalidOperationException($"Setup: '{path}' goes through '{node.Name}', which is a file or a link.");
        }
    }
}
