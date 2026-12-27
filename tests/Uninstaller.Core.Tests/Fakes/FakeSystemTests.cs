using Uninstaller.Core.Abstractions;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Fakes;

public sealed class FakeSystemTests
{
    [Fact]
    public void ReadOnlyCalls_LeaveMutationLogEmpty()
    {
        var system = FakeSystem.CreateDefault();
        system.FileSystem.AddFile(@"C:\Users\u\notes.txt", "x");
        system.Environment.AddDriveAlias(@"S:\", @"C:\Windows");
        IRegistry registry = system.Registry;
        IFileSystem fs = system.FileSystem;
        ISystemEnvironment environment = system.Environment;
        const string uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

        registry.KeyExists(RegistryHive.LocalMachine, RegistryView.Registry64, uninstall);
        registry.GetKeyInfo(RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\RegisteredApplications");
        fs.ReadAllBytes(@"C:\Users\u\notes.txt");
        environment.GetDriveAliasTarget(@"S:\");
        registry.GetSubKeyNames(RegistryHive.LocalMachine, RegistryView.Registry32, uninstall);
        registry.GetValueNames(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Microsoft\Windows\CurrentVersion\Uninstall");
        registry.GetValue(RegistryHive.LocalMachine, RegistryView.Registry64, uninstall, "x");
        fs.Exists(@"C:\Windows");
        fs.GetEntry(@"C:\Users\u");
        fs.EnumerateDirectory(@"C:\Users\u");
        _ = fs.EnumerateRecursive(@"C:\").ToList();
        fs.TryGetLongPath(@"C:\Program Files");
        environment.ExpandEnvironmentVariables(@"%APPDATA%\x");
        foreach (var folder in Enum.GetValues<KnownFolder>())
        {
            environment.GetKnownFolder(folder);
        }

        environment.GetVolumes();
        environment.GetVolumeForPath(@"C:\Windows");
        _ = environment.CurrentUserSid;

        Assert.True(system.Mutations.IsEmpty);
        Assert.Empty(system.Mutations.Removals);
    }

    [Fact]
    public void CreateDefault_KnownFoldersExistAndAgreeWithVariables()
    {
        var system = FakeSystem.CreateDefault("alice");
        ISystemEnvironment environment = system.Environment;

        foreach (var folder in Enum.GetValues<KnownFolder>())
        {
            var path = environment.GetKnownFolder(folder);
            Assert.NotNull(path);
            Assert.True(system.FileSystem.GetEntry(path)!.IsDirectory, $"{folder} = '{path}' is not a directory.");
        }

        Assert.Equal(@"C:\", environment.GetKnownFolder(KnownFolder.SystemDrive));
        Assert.Equal(@"C:\Users\alice\AppData\Roaming", environment.ExpandEnvironmentVariables("%APPDATA%"));
        Assert.Equal(environment.GetKnownFolder(KnownFolder.UserTemp), environment.ExpandEnvironmentVariables("%TEMP%"));
        Assert.Equal(environment.GetKnownFolder(KnownFolder.UserProfile), environment.ExpandEnvironmentVariables("%HOMEDRIVE%%HOMEPATH%"));
        Assert.Equal(environment.GetKnownFolder(KnownFolder.ProgramFilesX86), environment.ExpandEnvironmentVariables("%ProgramFiles(x86)%"));
        Assert.Equal(environment.GetKnownFolder(KnownFolder.Windows), environment.ExpandEnvironmentVariables("%SystemRoot%"));
        Assert.Equal(new VolumeInfo(@"C:\", VolumeKind.Fixed, "NTFS", true), Assert.Single(environment.GetVolumes()));
        Assert.True(system.Mutations.IsEmpty);
    }

    [Fact]
    public void CreateDefault_HasUninstallKeysInBothViews()
    {
        IRegistry registry = FakeSystem.CreateDefault().Registry;
        const string uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

        Assert.True(registry.KeyExists(RegistryHive.LocalMachine, RegistryView.Registry64, uninstall));
        Assert.True(registry.KeyExists(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"));
        Assert.True(registry.KeyExists(RegistryHive.CurrentUser, RegistryView.Registry64, uninstall));
    }

    [Fact]
    public void SharedLog_OrdersMutationsAcrossFakes()
    {
        var system = FakeSystem.CreateDefault();

        system.Registry.CreateKey(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\App");
        system.FileSystem.CreateDirectory(@"C:\Program Files\App");
        system.Registry.DeleteKeyTree(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\App");
        system.FileSystem.DeleteEmptyDirectory(@"C:\Program Files\App");

        Assert.Equal(
            [MutationKind.CreateRegistryKey, MutationKind.CreateDirectory, MutationKind.DeleteRegistryKeyTree, MutationKind.DeleteEmptyDirectory],
            system.Mutations.All.Select(m => m.Kind));
        Assert.Equal([1L, 2, 3, 4], system.Mutations.All.Select(m => m.Sequence));
        Assert.Equal([MutationKind.DeleteRegistryKeyTree, MutationKind.DeleteEmptyDirectory], system.Mutations.HardDeletions.Select(m => m.Kind));
        Assert.Same(system.Mutations, system.Registry.Log);
        Assert.Same(system.Mutations, system.FileSystem.Log);
    }

    // ---- S1-2 / ИС-2: quarantine (Move) is a removal; the physical object is logged ----

    [Fact]
    public void ForeignFileMovedToQuarantine_CaughtByRemovals_NotAHardDeletion()
    {
        // F-087 in miniature: the executor wrongly quarantines a file of another program.
        const string foreign = @"D:\SteamLibrary\steamapps\common\Game\discord-rpc.dll";
        var system = FakeSystem.CreateDefault();
        system.FileSystem.AddFile(foreign, "rpc").AddDirectory(@"D:\$UninstallerQuarantine");

        system.FileSystem.Move(foreign, @"D:\$UninstallerQuarantine\1.dll");

        var removal = Assert.Single(system.Mutations.Removals);
        Assert.Equal(MutationKind.Move, removal.Kind);
        Assert.True(removal.IsRemoval);
        Assert.False(removal.IsHardDeletion);
        Assert.Equal(foreign, removal.PhysicalTarget);
        Assert.Empty(system.Mutations.HardDeletions);
    }

    public static TheoryData<string> SuccessfulOperations =>
    [
        "CreateDirectory", "CreateProtectedDirectory", "SetAttributes", "Move", "DeleteFile", "DeleteEmptyDirectory",
        "DeleteReparsePoint", "WriteAllBytesAtomic", "AppendLine",
    ];

    [Theory]
    [MemberData(nameof(SuccessfulOperations))]
    public void SuccessfulFsMutations_PhysicalTargetEqualsTarget(string operation)
    {
        var fs = new FakeFileSystem()
            .AddFile(@"C:\Data\f.txt", "x")
            .AddDirectory(@"C:\Data\Empty")
            .AddJunction(@"C:\Data\Link", @"C:\Windows");
        Action run = operation switch
        {
            "CreateDirectory" => () => fs.CreateDirectory(@"c:\data\New"),
            "CreateProtectedDirectory" => () => fs.CreateProtectedDirectory(@"c:\data\empty", grantUsersRead: true),
            "SetAttributes" => () => fs.SetAttributes(@"c:\data\F.TXT", FileAttributes.Hidden),
            "Move" => () => fs.Move(@"c:\data\F.TXT", @"c:\data\g.txt"),
            "DeleteFile" => () => fs.DeleteFile(@"c:\data\F.TXT"),
            "DeleteEmptyDirectory" => () => fs.DeleteEmptyDirectory(@"c:\data\empty"),
            "DeleteReparsePoint" => () => fs.DeleteReparsePoint(@"c:\data\link"),
            "WriteAllBytesAtomic" => () => fs.WriteAllBytesAtomic(@"c:\data\F.TXT", "y"u8.ToArray()),
            "AppendLine" => () => fs.AppendLine(@"c:\data\F.TXT", "y"),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };

        run();

        Assert.NotEmpty(fs.Log.All);
        Assert.All(fs.Log.All, m =>
        {
            Assert.Null(m.Failure);
            Assert.NotNull(m.PhysicalTarget);
            Assert.StartsWith(@"C:\Data\", m.PhysicalTarget, StringComparison.Ordinal);
            Assert.Equal(m.Target, m.PhysicalTarget, ignoreCase: true);
        });
    }

    [Fact]
    public void Registry32Delete_PhysicalTargetIsWow6432Node()
    {
        var registry = new FakeRegistry().AddKey(RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Acme");

        registry.DeleteKeyTree(RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Acme");

        var deletion = Assert.Single(registry.Log.Removals);
        Assert.Equal(@"HKLM\SOFTWARE\Acme", deletion.Target);
        Assert.Equal(@"HKLM\SOFTWARE\WOW6432Node\Acme", deletion.PhysicalTarget);
    }

    [Fact]
    public void MutationLog_IsThreadSafe()
    {
        var system = new FakeSystem();
        system.FileSystem.AddDirectory(@"C:\data");

        Parallel.For(0, 200, i => system.FileSystem.AppendLine($@"C:\data\{i % 7}.jsonl", $"line {i}"));

        Assert.Equal(400, system.Mutations.All.Count);
        Assert.Equal(Enumerable.Range(1, 400).Select(i => (long)i), system.Mutations.All.Select(m => m.Sequence));
    }
}
