using Uninstaller.Contracts;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.IntegrationTests.Sandbox;

namespace Uninstaller.Platform.IntegrationTests.Contracts;

/// <summary>The real side of the F-003 contract set: Platform inside a fresh S-17 sandbox (FR-12, FR-14).</summary>
internal sealed class RealFileSystemWorld(bool forceSegmentWalk) : IFileSystemContractWorld
{
    private readonly TestSandbox _sandbox = new(forceSegmentWalk);

    public IFileSystem FileSystem => _sandbox.FileSystem;

    public string Root => _sandbox.Directory;

    public string? OtherVolumeRoot { get; } = DriveInfo.GetDrives()
        .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
        .Select(d => d.Name)
        .FirstOrDefault(name => !name.Equals(Path.GetPathRoot(TestSandbox.TempRoot()), StringComparison.OrdinalIgnoreCase));

    public void CreateDirectory(string path)
    {
        _sandbox.EnsureInside(path);
        Directory.CreateDirectory(RawSetup.Extended(path));
    }

    public void CreateFile(string path, byte[] content)
    {
        _sandbox.EnsureInside(path);
        Directory.CreateDirectory(RawSetup.Extended(path[..path.LastIndexOf('\\')]));
        File.WriteAllBytes(RawSetup.Extended(path), content);
    }

    public void CreateJunction(string path, string target)
    {
        _sandbox.EnsureInside(path);
        _sandbox.EnsureInside(target);
        RawSetup.CreateJunction(path, target);
    }

    public void CreateHardLink(string path, string existingFile)
    {
        _sandbox.EnsureInside(path);
        _sandbox.EnsureInside(existingFile);
        Qa.QaRaw.CreateHardLink(path, existingFile);
    }

    public bool TryCreateSymbolicLink(string path, string target, bool isDirectory, out string? skipReason)
    {
        _sandbox.EnsureInside(path);
        _sandbox.EnsureInside(target);
        try
        {
            if (isDirectory)
            {
                Directory.CreateSymbolicLink(RawSetup.Extended(path), target);
            }
            else
            {
                File.CreateSymbolicLink(RawSetup.Extended(path), target);
            }

            skipReason = null;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            skipReason = $"Symbolic links cannot be created (privilege / developer mode): {e.Message}";
            return false;
        }
    }

    public void SetAttributes(string path, FileAttributes attributes)
    {
        _sandbox.EnsureInside(path);

        RawSetup.SetAttributes(path, attributes);
    }

    public IDisposable HoldExclusive(string path)
    {
        _sandbox.EnsureInside(path);
        return File.OpenHandle(RawSetup.Extended(path), FileMode.Open, FileAccess.Read, FileShare.None);
    }

    public void ReplaceWithJunction(string path, string target)
    {
        _sandbox.EnsureInside(path);
        _sandbox.EnsureInside(target);
        Directory.Move(RawSetup.Extended(path), RawSetup.Extended(path + ".replaced-" + Guid.NewGuid().ToString("N")[..8]));
        RawSetup.CreateJunction(path, target);
    }

    public string? TryGetOrCreateShortName(string path, out string? skipReason)
    {
        _sandbox.EnsureInside(path);
        var shortName = RawSetup.ShortName(path);
        skipReason = shortName is null ? "8.3 short names are disabled on the sandbox volume." : null;
        return shortName;
    }

    public bool TryCreateCaseSensitiveDirectory(string path, out string? skipReason)
    {
        CreateDirectory(path);
        skipReason = RawSetup.EnableCaseSensitivity(path);
        return skipReason is null;
    }

    public byte[] ReadRaw(string path) => File.ReadAllBytes(RawSetup.Extended(path));

    public bool ExistsRaw(string path) => RawSetup.GetAttributes(path) is not null;

    public FileAttributes AttributesRaw(string path) => RawSetup.GetAttributes(path) ?? throw new IOException($"'{path}' does not exist.");

    public void Dispose() => _sandbox.Dispose();
}

internal sealed class RealRegistryWorld : IRegistryContractWorld
{
    private readonly TestSandbox _sandbox = new();

    public IRegistry Registry => _sandbox.Registry;

    public string CurrentUserSid => _sandbox.Environment.CurrentUserSid;

    public string Root => _sandbox.RegistryRoot;

    public void CreateLink(string linkSubKey, string targetSubKey)
    {
        _sandbox.EnsureInsideRegistry(linkSubKey);
        _sandbox.EnsureInsideRegistry(targetSubKey);
        RawSetup.CreateRegistryLink(linkSubKey, $@"\REGISTRY\USER\{CurrentUserSid}\{targetSubKey}");
    }

    /// <summary>The probes read the real system (read-only).</summary>
    public void PrepareSystemProbes()
    {
    }

    public void Dispose() => _sandbox.Dispose();
}

internal sealed class RealEnvironmentWorld : IEnvironmentContractWorld
{
    private readonly TestSandbox _sandbox = new();

    public ISystemEnvironment Environment => _sandbox.Environment;

    public string ExistingFolder => _sandbox.Directory;

    public string SystemDriveRoot { get; } = Path.GetPathRoot(System.Environment.SystemDirectory)!;

    public string UndefinedDriveRoot => FreeLetters().FirstOrDefault() ?? throw new InvalidOperationException("No undefined drive letter.");

    public void SetVariable(string name, string value)
    {
        RawSetup.SetProcessVariable(name, value);
        _sandbox.RegisterCleanup(() => RawSetup.SetProcessVariable(name, null));
    }

    /// <summary>subst of a free letter (session device namespace, no change on disk); removed on dispose in any outcome.</summary>
    public bool TryDefineDriveAlias(string folder, out string driveRoot, out string? skipReason)
    {
        _sandbox.EnsureInside(folder);
        driveRoot = FreeLetters().FirstOrDefault() ?? string.Empty;
        if (driveRoot.Length == 0)
        {
            skipReason = "No free drive letter for subst.";
            return false;
        }

        var device = driveRoot[..2];
        if (!RawSetup.DefineDriveAlias(device, folder))
        {
            skipReason = "DefineDosDevice refused the alias.";
            return false;
        }

        _sandbox.RegisterCleanup(() =>
        {
            if (!RawSetup.RemoveDriveAlias(device, folder))
            {
                throw new IOException($"Cannot remove the drive alias {device}.");
            }
        });
        skipReason = null;
        return true;
    }

    public void Dispose() => _sandbox.Dispose();

    private static IEnumerable<string> FreeLetters()
    {
        var used = System.Environment.GetLogicalDrives().Select(d => char.ToUpperInvariant(d[0])).ToHashSet();
        return Enumerable.Range(0, 20).Select(i => (char)('Z' - i))
            .Where(c => !used.Contains(c) && !RawSetup.IsDosDeviceDefined(c + ":"))
            .Select(c => c + @":\");
    }
}
