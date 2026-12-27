using Uninstaller.Core.Abstractions;

namespace Uninstaller.Contracts;

/// <summary>A world the file-system contract tests run in: the fake one (Core.Tests) or the real sandbox
/// (Platform.IntegrationTests). Setup methods act directly on the world (not through the contract under test) and only
/// inside Root.</summary>
public interface IFileSystemContractWorld : IDisposable
{
    IFileSystem FileSystem { get; }

    /// <summary>Existing empty directory, "X:\...\&lt;guid&gt;"; every path a test touches is under it.</summary>
    string Root { get; }

    /// <summary>Root of another local fixed volume ("D:\"), or null — the cross-volume test is skipped.</summary>
    string? OtherVolumeRoot { get; }

    /// <summary>Parents created; names may end with '.'/' '.</summary>
    void CreateDirectory(string path);

    void CreateFile(string path, byte[] content);

    /// <summary>Target inside Root (may be missing).</summary>
    void CreateJunction(string path, string target);

    /// <summary>A second name of an existing file (both inside Root).</summary>
    void CreateHardLink(string path, string existingFile);

    /// <returns>False with a reason when the OS refuses (no privilege / developer mode) — the test is skipped.</returns>
    bool TryCreateSymbolicLink(string path, string target, bool isDirectory, out string? skipReason);

    /// <summary>Attributes of the entry itself (ReadOnly on a directory / link included).</summary>
    void SetAttributes(string path, FileAttributes attributes);

    /// <summary>Opens the file without any sharing until disposed (real) / MarkBusy (fake).</summary>
    IDisposable HoldExclusive(string path);

    /// <summary>Models another process: renames the directory away and puts a junction to target at its place.</summary>
    void ReplaceWithJunction(string path, string target);

    /// <returns>8.3 name of the last segment, or null with a reason when short names are disabled on the volume.</returns>
    string? TryGetOrCreateShortName(string path, out string? skipReason);

    bool TryCreateCaseSensitiveDirectory(string path, out string? skipReason);

    /// <summary>Content check bypassing the contract.</summary>
    byte[] ReadRaw(string path);

    /// <summary>The entry itself exists (a dangling link included).</summary>
    bool ExistsRaw(string path);

    FileAttributes AttributesRaw(string path);
}

public interface IRegistryContractWorld : IDisposable
{
    IRegistry Registry { get; }

    string CurrentUserSid { get; }

    /// <summary>HKCU subkey "Software\UninstallerTests\&lt;guid&gt;", exists and is empty.</summary>
    string Root { get; }

    /// <summary>Foreign REG_LINK at HKCU\linkSubKey -> HKCU\targetSubKey (both under Root; the target may be missing).</summary>
    void CreateLink(string linkSubKey, string targetSubKey);

    /// <summary>Fake: populates HKLM/HKCU with the real Windows layout used by the read-only probes. Real: no-op.</summary>
    void PrepareSystemProbes();
}

public interface IEnvironmentContractWorld : IDisposable
{
    ISystemEnvironment Environment { get; }

    /// <summary>An existing folder the world owns (the FS sandbox for the real world), long form, no trailing '\'.</summary>
    string ExistingFolder { get; }

    /// <summary>Defines a process-local variable (unique name) for the test; removed on dispose. "" is a defined empty value.</summary>
    void SetVariable(string name, string value);

    /// <summary>Real: subst of a free letter onto folder, removed on dispose even on failure. Fake: AddDriveAlias.
    /// False with a reason when there is no free letter.</summary>
    bool TryDefineDriveAlias(string folder, out string driveRoot, out string? skipReason);

    /// <summary>"C:\".</summary>
    string SystemDriveRoot { get; }

    /// <summary>A letter that is not defined at all.</summary>
    string UndefinedDriveRoot { get; }
}
