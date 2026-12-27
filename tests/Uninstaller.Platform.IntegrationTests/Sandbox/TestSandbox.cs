using System.Diagnostics;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Environment;
using Uninstaller.Platform.FileSystem;
using Uninstaller.Platform.Registry;

namespace Uninstaller.Platform.IntegrationTests.Sandbox;

/// <summary>
/// One test's sandbox (F-003 FR-12, SAFETY S-17): %TEMP%\UninstallerTests\&lt;guid&gt; and HKCU\Software\UninstallerTests\&lt;guid&gt;.
/// Every mutating call of <see cref="FileSystem"/> / <see cref="Registry"/> is checked BEFORE it reaches the system; a call
/// outside the sandbox never runs and is recorded. Dispose removes both (also after a failed test) and fails if any violation
/// was recorded and not taken, or if the cleanup failed.
/// </summary>
public sealed class TestSandbox : IDisposable
{
    public const string RegistryParent = @"Software\UninstallerTests";

    private static readonly Lock SweepGate = new();
    private static bool s_swept;

    private readonly WindowsFileSystem _realFileSystem;
    private readonly WindowsRegistry _realRegistry;
    private readonly List<SandboxViolationException> _violations = [];
    private readonly List<Action> _cleanups = [];
    private readonly Lock _gate = new();
    private readonly string _guid = Guid.NewGuid().ToString("N");
    private readonly string _ownerFile;
    private bool _disposed;

    public TestSandbox()
        : this(forceSegmentWalk: false)
    {
    }

    /// <param name="forceSegmentWalk">The sandboxed file system uses the FR-21 segment walk for every mutation.</param>
    public TestSandbox(bool forceSegmentWalk)
    {
        SweepStaleSandboxes();
        var tempRoot = TempRoot();
        System.IO.Directory.CreateDirectory(tempRoot);
        var directory = Path.Combine(tempRoot, _guid);
        System.IO.Directory.CreateDirectory(directory);
        _ownerFile = directory + ".owner";
        File.WriteAllText(_ownerFile, OwnerMarker());

        _realFileSystem = new WindowsFileSystem(forceSegmentWalk);
        Environment = new WindowsSystemEnvironment();
        _realRegistry = new WindowsRegistry(Environment);

        // 8.3 segments in %TEMP% would make literal paths differ from the stored names the contract returns.
        Directory = _realFileSystem.TryGetLongPath(directory) ?? directory;
        RegistryRoot = RegistryParent + "\\" + _guid;
        using (var parent = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RegistryParent))
        {
            parent.SetValue(_guid, OwnerMarker());
        }

        Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RegistryRoot).Dispose();
        FileSystem = new SandboxedFileSystem(_realFileSystem, this);
        Registry = new SandboxedRegistry(_realRegistry, this);
    }

    /// <summary>Absolute, long form, no prefix, no trailing '\'.</summary>
    public string Directory { get; }

    /// <summary>"Software\UninstallerTests\&lt;guid&gt;" in HKCU.</summary>
    public string RegistryRoot { get; }

    public IFileSystem FileSystem { get; }

    public IRegistry Registry { get; }

    /// <summary>Read-only contract: not intercepted.</summary>
    public ISystemEnvironment Environment { get; }

    /// <summary>Self-test hook (safety-1 T-4): Dispose skips the Platform primitives and goes straight to the raw fallback.</summary>
    internal bool ForceRawCleanup { get; set; }

    /// <summary>Literal containment: ordinal ignore case, on a segment boundary; "." / ".." / '/' never count as inside.</summary>
    public bool IsInside(string? path)
    {
        if (path is null || path.Contains('/', StringComparison.Ordinal))
        {
            return false;
        }

        var inside = path.Equals(Directory, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(Directory + "\\", StringComparison.OrdinalIgnoreCase);
        return inside && !path.Split('\\').Any(s => s is "." or "..");
    }

    public bool IsInsideRegistry(RegistryHive hive, string? subKey) =>
        hive == RegistryHive.CurrentUser
        && subKey is not null
        && (subKey.Equals(RegistryRoot, StringComparison.OrdinalIgnoreCase)
            || subKey.StartsWith(RegistryRoot + "\\", StringComparison.OrdinalIgnoreCase));

    /// <summary>For setup helpers: throws (and records) a violation for a path outside the sandbox.</summary>
    public void EnsureInside(string path)
    {
        if (!IsInside(path))
        {
            throw Violation("setup", path);
        }
    }

    public void EnsureInsideRegistry(string subKey)
    {
        if (!IsInsideRegistry(RegistryHive.CurrentUser, subKey))
        {
            throw Violation("setup", @"HKCU\" + subKey);
        }
    }

    /// <summary>Runs first on Dispose (subst removal, VHD detach); errors are aggregated.</summary>
    public void RegisterCleanup(Action action)
    {
        lock (_gate)
        {
            _cleanups.Add(action);
        }
    }

    /// <summary>Acknowledges expected violations (AC-12).</summary>
    public IReadOnlyList<SandboxViolationException> TakeViolations()
    {
        lock (_gate)
        {
            var taken = _violations.ToList();
            _violations.Clear();
            return taken;
        }
    }

    internal SandboxViolationException Violation(string operation, string target)
    {
        var violation = new SandboxViolationException(operation, target);
        lock (_gate)
        {
            _violations.Add(violation);
        }

        return violation;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var errors = new List<string>();
        List<Action> cleanups;
        lock (_gate)
        {
            cleanups = [.. _cleanups];
        }

        foreach (var cleanup in Enumerable.Reverse(cleanups))
        {
            Try(errors, "cleanup action", cleanup);
        }

        CleanDirectory(errors);
        CleanRegistry(errors);
        // The owner markers go only with what they mark: a leftover stays findable for the NFR-3 sweep of a later run.
        if (RawSetup.GetAttributes(Directory) is null)
        {
            Try(errors, "owner marker", () => File.Delete(_ownerFile));
        }

        using (var leftover = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RegistryRoot))
        {
            if (leftover is null)
            {
                Try(errors, "owner value", () =>
                {
                    using var parent = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RegistryParent, writable: true);
                    parent?.DeleteValue(_guid, throwOnMissingValue: false);
                });
            }
        }

        var violations = TakeViolations();
        errors.AddRange(violations.Select(v => v.Message));
        if (errors.Count > 0)
        {
            throw new InvalidOperationException("Sandbox (S-17) problems:" + System.Environment.NewLine + string.Join(System.Environment.NewLine, errors));
        }
    }

    internal static string TempRoot() => Path.Combine(Path.GetTempPath(), "UninstallerTests");

    /// <summary>Platform primitives bottom-up (ReadOnly cleared first); twin names (data only, InvalidPath) — raw by "\\?\".</summary>
    private void CleanDirectory(List<string> errors)
    {
        try
        {
            if (ForceRawCleanup)
            {
                throw new IOException("Raw fallback forced (self-test).");
            }

            if (!_realFileSystem.Exists(Directory))
            {
                return;
            }

            var entries = _realFileSystem.EnumerateRecursive(Directory).ToList();
            if (entries.FirstOrDefault(e => e.ContentError is not null) is { } unlisted)
            {
                throw new IOException($"Cannot list '{unlisted.Path}' ({unlisted.ContentError}).");
            }

            foreach (var entry in Enumerable.Reverse(entries))
            {
                DeleteEntry(entry);
            }

            _realFileSystem.DeleteEmptyDirectory(Directory);
        }
        catch (Exception e)
        {
            errors.Add($"Sandbox directory '{Directory}' was not removed by Platform primitives: {e.Message}");
            Try(errors, "raw directory removal", () => RawSetup.RemoveTreeNoFollow(Directory));
        }
    }

    private void DeleteEntry(FileSystemEntry entry)
    {
        try
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReadOnly))
            {
                const FileAttributes settable = FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive | FileAttributes.NotContentIndexed;
                _realFileSystem.SetAttributes(entry.Path, entry.Attributes & settable);
            }

            if (entry.IsReparsePoint)
            {
                _realFileSystem.DeleteReparsePoint(entry.Path);
            }
            else if (entry.IsDirectory)
            {
                _realFileSystem.DeleteEmptyDirectory(entry.Path);
            }
            else
            {
                _realFileSystem.DeleteFile(entry.Path);
            }
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.InvalidPath)
        {
            // Names ending with '.' or ' ' are data only for the contract (AC-21): removed raw, never followed.
            var raw = RawSetup.Extended(entry.Path);
            RawSetup.SetAttributes(entry.Path, entry.Attributes & ~(FileAttributes.ReadOnly | FileAttributes.Directory | FileAttributes.ReparsePoint));
            if (entry.IsDirectory)
            {
                System.IO.Directory.Delete(raw);
            }
            else
            {
                File.Delete(raw);
            }
        }
    }

    private void CleanRegistry(List<string> errors)
    {
        try
        {
            if (ForceRawCleanup)
            {
                throw new IOException("Raw fallback forced (self-test).");
            }

            if (_realRegistry.KeyExists(RegistryHive.CurrentUser, RegistryView.Registry64, RegistryRoot))
            {
                _realRegistry.DeleteKeyTree(RegistryHive.CurrentUser, RegistryView.Registry64, RegistryRoot);
            }
        }
        catch (Exception e)
        {
            errors.Add($"Sandbox key 'HKCU\\{RegistryRoot}' was not removed by Platform primitives: {e.Message}");
            // Never DeleteSubKeyTree: it opens subkeys by name and follows REG_LINK into foreign keys (BUG-003-04).
            Try(errors, "raw key removal", () => RawSetup.DeleteRegistryTreeNoFollow(RegistryRoot));
        }
    }

    private static void Try(List<string> errors, string what, Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            errors.Add($"{what}: {e.Message}");
        }
    }

    private static string OwnerMarker()
    {
        using var process = Process.GetCurrentProcess();
        return $"{process.Id}|{process.StartTime.ToUniversalTime().Ticks}";
    }

    /// <summary>Shared read/write/delete: a live sandbox disposing in parallel must still be able to delete its marker.</summary>
    private static string ReadOwnerMarker(string owner)
    {
        using var stream = new FileStream(owner, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static bool IsOwnerAlive(string? marker)
    {
        var parts = marker?.Split('|');
        if (parts is not { Length: 2 } || !int.TryParse(parts[0], out var pid) || !long.TryParse(parts[1], out var ticks))
        {
            return true;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            return process.StartTime.ToUniversalTime().Ticks == ticks;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (Exception)
        {
            // Cannot tell: keep it (never remove something that may belong to a running test).
            return true;
        }
    }

    /// <summary>NFR-3: once per process (or again when forced by the self-test), removes sandboxes left by test processes
    /// that no longer run. Sandboxes of live processes (this one included) are kept.</summary>
    internal static void SweepStaleSandboxes(bool force = false)
    {
        lock (SweepGate)
        {
            if (s_swept && !force)
            {
                return;
            }

            s_swept = true;
        }

        var tempRoot = TempRoot();
        if (System.IO.Directory.Exists(tempRoot))
        {
            foreach (var owner in System.IO.Directory.EnumerateFiles(tempRoot, "*.owner"))
            {
                try
                {
                    if (IsOwnerAlive(ReadOwnerMarker(owner)))
                    {
                        continue;
                    }

                    var directory = owner[..^".owner".Length];
                    RawSetup.RemoveTreeNoFollow(directory);
                    File.Delete(owner);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Best effort; the next run tries again.
                }
            }
        }

        using var parent = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RegistryParent, writable: true);
        if (parent is null)
        {
            return;
        }

        var registry = new WindowsRegistry(new WindowsSystemEnvironment());
        foreach (var name in parent.GetValueNames())
        {
            if (IsOwnerAlive(parent.GetValue(name) as string))
            {
                continue;
            }

            try
            {
                var key = RegistryParent + "\\" + name;
                if (registry.KeyExists(RegistryHive.CurrentUser, RegistryView.Registry64, key))
                {
                    registry.DeleteKeyTree(RegistryHive.CurrentUser, RegistryView.Registry64, key);
                }

                parent.DeleteValue(name, throwOnMissingValue: false);
            }
            catch (SystemIoException)
            {
                // Best effort.
            }
        }
    }
}

public sealed class SandboxViolationException(string operation, string target)
    : Exception($"Sandbox violation: {operation} outside the sandbox: '{target}'")
{
    public string Operation { get; } = operation;

    public string Target { get; } = target;
}
