using Uninstaller.Contracts;
using Uninstaller.Core.Abstractions;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Contracts;

/// <summary>The fake side of the F-003 contract set: worlds made of the Testing fakes (FR-14).</summary>
internal sealed class FakeFileSystemWorld : IFileSystemContractWorld
{
    private readonly FakeFileSystem _fs = new();

    public FakeFileSystemWorld()
    {
        Root = @"C:\Sandbox\" + Guid.NewGuid().ToString("N");
        _fs.AddDirectory(Root).AddDirectory(@"D:\");
    }

    public IFileSystem FileSystem => _fs;

    public string Root { get; }

    public string? OtherVolumeRoot => @"D:\";

    public void CreateDirectory(string path) => _fs.AddDirectory(path);

    public void CreateFile(string path, byte[] content) => _fs.AddFile(path, content);

    public void CreateJunction(string path, string target) => _fs.AddJunction(path, target);

    // The fake does not share content between names; it models the link count and the file ID, which is what the contract exposes.
    public void CreateHardLink(string path, string existingFile)
    {
        _fs.AddFile(path, _fs.ReadAllBytes(existingFile));
        _fs.ShareIdentity(path, existingFile);
    }

    public bool TryCreateSymbolicLink(string path, string target, bool isDirectory, out string? skipReason)
    {
        _fs.AddSymbolicLink(path, target, isDirectory);
        skipReason = null;
        return true;
    }

    // The fake has no setup method for attributes; the contract's own SetAttributes is used (fakes only).
    public void SetAttributes(string path, FileAttributes attributes) => _fs.SetAttributes(path, attributes);

    public IDisposable HoldExclusive(string path)
    {
        _fs.MarkBusy(path, blockReads: true);
        return new Release(() => _fs.ReleaseBusy(path));
    }

    public void ReplaceWithJunction(string path, string target) => _fs.ReplaceWithJunction(path, target);

    public string? TryGetOrCreateShortName(string path, out string? skipReason)
    {
        skipReason = null;
        var name = path[(path.LastIndexOf('\\') + 1)..];
        var extension = name.Contains('.', StringComparison.Ordinal) ? name[name.LastIndexOf('.')..].ToUpperInvariant() : string.Empty;
        var shortName = name.Replace(" ", string.Empty, StringComparison.Ordinal)[..6].ToUpperInvariant() + "~1" + extension;
        _fs.AddShortName(path, shortName);
        return shortName;
    }

    public bool TryCreateCaseSensitiveDirectory(string path, out string? skipReason)
    {
        _fs.AddCaseSensitiveDirectory(path);
        skipReason = null;
        return true;
    }

    public byte[] ReadRaw(string path) => _fs.ReadAllBytes(path);

    public bool ExistsRaw(string path) => _fs.Exists(path);

    public FileAttributes AttributesRaw(string path) => _fs.GetEntry(path)!.Attributes;

    public void Dispose()
    {
    }

    private sealed class Release(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}

internal sealed class FakeRegistryWorld : IRegistryContractWorld
{
    private const RegistryHive Hklm = RegistryHive.LocalMachine;
    private const RegistryView R64 = RegistryView.Registry64;
    private readonly FakeRegistry _registry;

    public FakeRegistryWorld()
    {
        _registry = new FakeRegistry(currentUserSid: CurrentUserSid);
        Root = @"Software\UninstallerTests\" + Guid.NewGuid().ToString("N");
        _registry.AddKey(RegistryHive.CurrentUser, R64, Root);
    }

    public IRegistry Registry => _registry;

    public string CurrentUserSid => FakeSystemEnvironment.DefaultCurrentUserSid;

    public string Root { get; }

    public void CreateLink(string linkSubKey, string targetSubKey) =>
        _registry.AddLink(RegistryHive.CurrentUser, R64, linkSubKey, $@"\REGISTRY\USER\{CurrentUserSid}\{targetSubKey}");

    /// <summary>The real Windows layout the probes read (measured on Windows 11, see P-01 design).</summary>
    public void PrepareSystemProbes()
    {
        const string current = @"SOFTWARE\Microsoft\Windows\CurrentVersion";
        const string wowCurrent = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion";
        _registry
            .AddValue(Hklm, R64, current + @"\Uninstall\{Native64}", "DisplayName", RegistryValue.String("Native"))
            .AddKey(Hklm, R64, current + @"\Uninstall\Shared")
            .AddValue(Hklm, R64, wowCurrent + @"\Uninstall\{Only32}", "DisplayName", RegistryValue.String("Only32"))
            .AddKey(Hklm, R64, wowCurrent + @"\Uninstall\Shared")
            .AddValue(Hklm, R64, current + @"\App Paths\app.exe", string.Empty, RegistryValue.String(@"C:\App\app.exe"))
            .AddLink(Hklm, R64, wowCurrent + @"\App Paths", @"\REGISTRY\MACHINE\" + current + @"\App Paths")
            .AddValue(Hklm, R64, @"SOFTWARE\Classes\.txt", string.Empty, RegistryValue.String("txtfile"))
            .AddKey(Hklm, R64, @"SOFTWARE\Classes\.txt\ShellNew")
            .AddKey(Hklm, R64, @"SOFTWARE\Classes\CLSID\{Clsid64}")
            .AddKey(Hklm, R64, @"SOFTWARE\Classes\Wow6432Node\CLSID\{Clsid32}")
            .AddKey(Hklm, R64, @"SOFTWARE\Classes\Interface\{Interface64}")
            .AddKey(Hklm, R64, @"SOFTWARE\Classes\Wow6432Node\Interface\{Interface32}")
            .AddKey(Hklm, R64, @"SOFTWARE\Classes\AppID\{Shared}")
            .AddLink(Hklm, R64, @"SOFTWARE\Classes\Wow6432Node\AppID", @"\REGISTRY\MACHINE\SOFTWARE\Classes\AppID")
            .AddLink(Hklm, R64, @"SOFTWARE\WOW6432Node\Classes", @"\REGISTRY\MACHINE\SOFTWARE\Classes\Wow6432Node");
    }

    public void Dispose()
    {
    }
}

internal sealed class FakeEnvironmentWorld : IEnvironmentContractWorld
{
    private readonly FakeSystemEnvironment _environment = new();

    public FakeEnvironmentWorld()
    {
        _environment.AddVolume(SystemDriveRoot, VolumeKind.Fixed, isSystem: true);
    }

    public ISystemEnvironment Environment => _environment;

    public string ExistingFolder { get; } = @"C:\Sandbox\" + Guid.NewGuid().ToString("N");

    public string SystemDriveRoot => @"C:\";

    public string UndefinedDriveRoot => @"Q:\";

    public void SetVariable(string name, string value) => _environment.SetVariable(name, value);

    public bool TryDefineDriveAlias(string folder, out string driveRoot, out string? skipReason)
    {
        driveRoot = @"S:\";
        skipReason = null;
        _environment.AddDriveAlias(driveRoot, folder);
        return true;
    }

    public void Dispose()
    {
    }
}
