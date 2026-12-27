using Uninstaller.Core.Abstractions;

namespace Uninstaller.Platform.IntegrationTests.Sandbox;

/// <summary>S-17 decorator: every mutating member checks its target(s) BEFORE delegating; queries pass through (read-only).</summary>
internal sealed class SandboxedFileSystem(IFileSystem inner, TestSandbox sandbox) : IFileSystem
{
    public bool Exists(string path) => inner.Exists(path);

    public FileSystemEntry? GetEntry(string path) => inner.GetEntry(path);

    public IReadOnlyList<FileSystemEntry> EnumerateDirectory(string path) => inner.EnumerateDirectory(path);

    public IEnumerable<FileSystemEntry> EnumerateRecursive(string path) => inner.EnumerateRecursive(path);

    public string? TryGetLongPath(string path) => inner.TryGetLongPath(path);

    public byte[] ReadAllBytes(string path) => inner.ReadAllBytes(path);
    public void ReadChunks(string path, Func<ReadOnlyMemory<byte>, bool> consume) => inner.ReadChunks(path, consume);

    // File move tests can model the admin ACL of a pre-created root within their own sandbox.
    internal string? SimulatedAdminRoot { get; init; }

    public EntrySecurity? GetEntrySecurity(string path) =>
        path == SimulatedAdminRoot && sandbox.IsInside(path) && inner.GetEntrySecurity(path) is { } security
            ? security with { OwnerSid = "S-1-5-32-544", OnlyAdministratorsCanWrite = true, DaclProtected = true, OnlyTrustedCanChange = true }
            : inner.GetEntrySecurity(path);

    public FileObjectIdentity? GetObjectIdentity(string path) => inner.GetObjectIdentity(path);

    public FileObjectIdentity? GetQuarantineSourceIdentity(string path) => inner.GetQuarantineSourceIdentity(path);

    public void CreateNewProtectedDirectory(string path, bool grantUsersRead)
    {
        Check(nameof(CreateNewProtectedDirectory), path);
        inner.CreateNewProtectedDirectory(path, grantUsersRead);
    }

    public void CreateRestoreDirectory(string path)
    {
        Check(nameof(CreateRestoreDirectory), path);
        inner.CreateRestoreDirectory(path);
    }

    public void MoveFromQuarantine(string sourcePath, string destinationPath, FileAttributes expectedAttributes, FileObjectIdentity expectedIdentity)
    {
        Check(nameof(MoveFromQuarantine), sourcePath);
        Check(nameof(MoveFromQuarantine), destinationPath);
        inner.MoveFromQuarantine(sourcePath, destinationPath, expectedAttributes, expectedIdentity);
    }

    public void CreateDirectory(string path)
    {
        Check(nameof(CreateDirectory), path);
        inner.CreateDirectory(path);
    }

    public void CreateProtectedDirectory(string path, bool grantUsersRead)
    {
        Check(nameof(CreateProtectedDirectory), path);
        inner.CreateProtectedDirectory(path, grantUsersRead);
    }

    public void SetAttributes(string path, FileAttributes attributes)
    {
        Check(nameof(SetAttributes), path);
        inner.SetAttributes(path, attributes);
    }

    public FileSystemEntry? GetQuarantineSource(string path) => inner.GetQuarantineSource(path);

    public IReadOnlyList<FileSystemEntry> ListQuarantineSource(string path) => inner.ListQuarantineSource(path);

    public void MoveToQuarantine(string sourcePath, string destinationPath, FileAttributes expectedAttributes, FileObjectIdentity? expectedIdentity = null, bool requireEmpty = false)
    {
        Check(nameof(MoveToQuarantine), sourcePath);
        Check(nameof(MoveToQuarantine), destinationPath);
        inner.MoveToQuarantine(sourcePath, destinationPath, expectedAttributes, expectedIdentity, requireEmpty);
    }

    public void Move(string sourcePath, string destinationPath)
    {
        Check(nameof(Move), sourcePath);
        if (destinationPath is not null && !sandbox.IsInside(destinationPath) && !IsCrossVolumeProbe(destinationPath))
        {
            throw sandbox.Violation(nameof(Move), destinationPath);
        }

        inner.Move(sourcePath, destinationPath!);
    }

    public void DeleteFile(string path)
    {
        Check(nameof(DeleteFile), path);
        inner.DeleteFile(path);
    }

    public void DeleteEmptyDirectory(string path)
    {
        Check(nameof(DeleteEmptyDirectory), path);
        inner.DeleteEmptyDirectory(path);
    }

    public void DeleteReparsePoint(string path)
    {
        Check(nameof(DeleteReparsePoint), path);
        inner.DeleteReparsePoint(path);
    }

    public void WriteAllBytesAtomic(string path, ReadOnlyMemory<byte> content)
    {
        Check(nameof(WriteAllBytesAtomic), path);
        inner.WriteAllBytesAtomic(path, content);
    }

    public void AppendLine(string path, string line)
    {
        Check(nameof(AppendLine), path);
        inner.AppendLine(path, line);
    }

    /// <summary>null goes to the implementation (ArgumentNullException before any OS call).</summary>
    private void Check(string operation, string? path)
    {
        if (path is not null && !sandbox.IsInside(path))
        {
            throw sandbox.Violation(operation, path);
        }
    }

    /// <summary>
    /// AC-8: a move to another drive root whose destination parent does not exist. Platform must answer CrossVolume before
    /// touching the destination volume; even if it did not, there is no parent to write into.
    /// </summary>
    private bool IsCrossVolumeProbe(string destination)
    {
        if (destination.Length < 4 || destination[1] != ':' || destination[2] != '\\'
            || destination[..3].Equals(sandbox.Directory[..3], StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var slash = destination.LastIndexOf('\\');
        var parent = slash <= 2 ? destination[..3] : destination[..slash];
        try
        {
            return slash > 2 && !inner.Exists(parent);
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            return false;
        }
    }
}

/// <summary>S-17 decorator: mutations only in HKCU at or below the sandbox key (segment boundary); queries pass through.</summary>
internal sealed class SandboxedRegistry(IRegistry inner, TestSandbox sandbox) : IRegistry
{
    public bool KeyExists(RegistryHive hive, RegistryView view, string subKey) => inner.KeyExists(hive, view, subKey);

    public RegistryKeyInfo? GetKeyInfo(RegistryHive hive, RegistryView view, string subKey) => inner.GetKeyInfo(hive, view, subKey);

    public IReadOnlyList<string> GetSubKeyNames(RegistryHive hive, RegistryView view, string subKey) => inner.GetSubKeyNames(hive, view, subKey);

    public IReadOnlyList<string> GetValueNames(RegistryHive hive, RegistryView view, string subKey) => inner.GetValueNames(hive, view, subKey);

    public RegistryValue? GetValue(RegistryHive hive, RegistryView view, string subKey, string valueName) =>
        inner.GetValue(hive, view, subKey, valueName);

    public IReadOnlyList<(string Name, RegistryValue Value)> GetValues(RegistryHive hive, RegistryView view, string subKey, Func<string, bool> wanted) =>
        inner.GetValues(hive, view, subKey, wanted);

    public RegistryValueBytes? GetValueBytes(RegistryHive hive, RegistryView view, string subKey, string valueName) =>
        inner.GetValueBytes(hive, view, subKey, valueName);

    public bool HasAccess(RegistryHive hive, RegistryView view, string subKey, RegistryAccess access) => inner.HasAccess(hive, view, subKey, access);

    public bool TryCreateKey(RegistryHive hive, RegistryView view, string subKey)
    {
        Check(nameof(TryCreateKey), hive, view, subKey);
        return inner.TryCreateKey(hive, view, subKey);
    }

    public IRegistryBatch? BeginValueBatch(RegistryHive hive, RegistryView view) => inner.BeginValueBatch(hive, view);

    public bool TryCreateValue(RegistryHive hive, RegistryView view, string subKey, string name, RegistryValueBytes bytes, IRegistryBatch? batch = null)
    {
        Check(nameof(TryCreateValue), hive, view, subKey);
        return inner.TryCreateValue(hive, view, subKey, name, bytes, batch);
    }

    public void CreateKey(RegistryHive hive, RegistryView view, string subKey)
    {
        Check(nameof(CreateKey), hive, view, subKey);
        inner.CreateKey(hive, view, subKey);
    }

    public void SetValue(RegistryHive hive, RegistryView view, string subKey, string valueName, RegistryValue value)
    {
        Check(nameof(SetValue), hive, view, subKey);
        inner.SetValue(hive, view, subKey, valueName, value);
    }

    public void DeleteValue(RegistryHive hive, RegistryView view, string subKey, string valueName)
    {
        Check(nameof(DeleteValue), hive, view, subKey);
        inner.DeleteValue(hive, view, subKey, valueName);
    }

    public void DeleteKeyTree(RegistryHive hive, RegistryView view, string subKey)
    {
        Check(nameof(DeleteKeyTree), hive, view, subKey);
        inner.DeleteKeyTree(hive, view, subKey);
    }

    /// <summary>Argument errors (never reach the system) first, as the contract; then the sandbox rule.</summary>
    private void Check(string operation, RegistryHive hive, RegistryView view, string subKey)
    {
        RegistryViewMapping.ToPhysical(hive, view, subKey);
        if (subKey.Length == 0)
        {
            throw new ArgumentException("Mutating operations require a non-empty subKey.", nameof(subKey));
        }

        if (!sandbox.IsInsideRegistry(hive, subKey))
        {
            throw sandbox.Violation(operation, $@"{hive}\{subKey}");
        }
    }
}
