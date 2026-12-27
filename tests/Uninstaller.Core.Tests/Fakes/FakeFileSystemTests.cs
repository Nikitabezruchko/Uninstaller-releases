using System.Text;
using Uninstaller.Core.Abstractions;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Fakes;

public sealed class FakeFileSystemTests
{
    private const string Roaming = @"C:\Users\u\AppData\Roaming";

    // ---- AC-5, AC-6: junction into C:\Windows (S-13) ----

    [Fact]
    public void EnumerateRecursive_JunctionToWindows_NotDescended()
    {
        IFileSystem fs = JunctionWorld();

        var entries = fs.EnumerateRecursive(Roaming).ToList();

        var link = Assert.Single(entries, e => e.Name == "X");
        Assert.Equal($@"{Roaming}\X", link.Path);
        Assert.True(link.IsReparsePoint);
        Assert.True(link.IsDirectory);
        Assert.True(link.Attributes.HasFlag(FileAttributes.ReparsePoint));
        Assert.Equal(ReparsePointKind.Junction, link.ReparsePoint!.Kind);
        Assert.Equal(@"C:\Windows", link.ReparsePoint.Target);
        Assert.Null(link.ContentError);
        Assert.DoesNotContain(entries, e => e.Name.StartsWith("sys", StringComparison.Ordinal));
        Assert.All(entries, e => Assert.StartsWith(Roaming + "\\", e.Path, StringComparison.Ordinal));
    }

    [Fact]
    public void DeleteReparsePoint_TargetUntouched_SingleDeletionLogged()
    {
        var fs = JunctionWorld();

        fs.DeleteReparsePoint($@"{Roaming}\X");

        Assert.False(fs.Exists($@"{Roaming}\X"));
        Assert.Equal(3, fs.EnumerateDirectory(@"C:\Windows").Count);
        Assert.True(fs.Exists(@"C:\Windows\sys1.dll"));
        var deletion = Assert.Single(fs.Log.HardDeletions);
        Assert.Equal(MutationKind.DeleteReparsePoint, deletion.Kind);
        Assert.Equal($@"{Roaming}\X", deletion.Target);
        Assert.Null(deletion.Failure);
        Assert.Single(fs.Log.All);
    }

    // ---- S1-1 / ИС-1: mutations never pass a reparse point in an intermediate segment (S-13, S-14) ----

    public static TheoryData<string> MutatingOperations =>
    [
        "CreateDirectory", "CreateProtectedDirectory", "SetAttributes", "MoveSource", "MoveDestination", "DeleteFile",
        "DeleteEmptyDirectory", "DeleteReparsePoint", "WriteAllBytesAtomic", "AppendLine",
    ];

    [Theory]
    [MemberData(nameof(MutatingOperations))]
    public void Mutation_ThroughIntermediateJunction_LinkInPath_TargetIntact(string operation)
    {
        var fs = JunctionWorld()
            .AddDirectory(@"C:\Windows\empty")
            .AddSymbolicLink(@"C:\Windows\link", @"C:\Windows\sys2.dll", isDirectory: false)
            .AddFile($@"{Roaming}\own.dll", "own");
        var before = Snapshot(fs, @"C:\Windows");
        var x = $@"{Roaming}\X";

        AssertKind(IoErrorKind.LinkInPath, () => RunMutation(fs, operation, x, Roaming));

        Assert.Equal(before, Snapshot(fs, @"C:\Windows"));
        Assert.True(fs.Exists($@"{Roaming}\own.dll"));
        var attempt = Assert.Single(fs.Log.All);
        Assert.Equal(IoErrorKind.LinkInPath, attempt.Failure);
        Assert.Null(attempt.PhysicalTarget);
    }

    [Theory]
    [InlineData(ReparsePointKind.SymbolicLink)]
    [InlineData(ReparsePointKind.MountPoint)]
    [InlineData(ReparsePointKind.Other)]
    public void Mutation_ThroughIntermediateLinkOfAnyKind_LinkInPath(ReparsePointKind kind)
    {
        var fs = new FakeFileSystem().AddFile(@"C:\Windows\sys1.dll", "sys").AddDirectory(@"C:\q");
        _ = kind switch
        {
            ReparsePointKind.SymbolicLink => fs.AddSymbolicLink(@"C:\a\L", @"C:\Windows", isDirectory: true),
            ReparsePointKind.MountPoint => fs.AddReparsePoint(@"C:\a\L", new ReparsePointInfo(kind, ReparsePointInfo.MountPointTag, @"Volume{x}\"), isDirectory: true)
                .AddFile(@"C:\a\L\sys1.dll", "vol"),
            _ => fs.AddReparsePoint(@"C:\a\L", new ReparsePointInfo(kind, 0x9000001A, null), isDirectory: true)
                .AddFile(@"C:\a\L\sys1.dll", "cloud"),
        };

        AssertKind(IoErrorKind.LinkInPath, () => fs.DeleteFile(@"C:\a\L\sys1.dll"));
        AssertKind(IoErrorKind.LinkInPath, () => fs.Move(@"C:\a\L\sys1.dll", @"C:\q\sys1.dll"));

        Assert.True(fs.Exists(@"C:\Windows\sys1.dll"));
        Assert.True(fs.Exists(@"C:\a\L\sys1.dll"));
        Assert.Empty(fs.EnumerateDirectory(@"C:\q"));
    }

    [Fact]
    public void Race_FolderReplacedWithJunctionAfterGetEntry_MoveFailsLinkInPath()
    {
        const string cache = @"C:\Users\u\AppData\Local\Discord\cache";
        var fs = new FakeFileSystem()
            .AddFile(@"C:\Windows\System32\a.dll", "system")
            .AddFile($@"{cache}\a.dll", "discord")
            .AddDirectory(@"C:\$UninstallerQuarantine");

        // The guard's check (S-14 recheck) sees a plain file under plain folders...
        var checkedEntry = fs.GetEntry($@"{cache}\a.dll");
        Assert.NotNull(checkedEntry);
        Assert.False(checkedEntry.IsReparsePoint);

        // ...then another process swaps the folder for a junction before the action.
        fs.ReplaceWithJunction(cache, @"C:\Windows\System32");

        AssertKind(IoErrorKind.LinkInPath, () => fs.Move($@"{cache}\a.dll", @"C:\$UninstallerQuarantine\a.dll"));
        Assert.Equal("system"u8.ToArray(), fs.ReadAllBytes(@"C:\Windows\System32\a.dll"));
        Assert.Empty(fs.EnumerateDirectory(@"C:\$UninstallerQuarantine"));
        Assert.DoesNotContain(fs.Log.All, m => m.Failure is null);
    }

    [Fact]
    public void Query_ThroughIntermediateJunction_StillResolved()
    {
        var fs = JunctionWorld().AddFile(@"C:\Windows\System32\k.dll", "k");

        Assert.True(fs.Exists($@"{Roaming}\X\sys1.dll"));
        Assert.Equal($@"{Roaming}\X\sys1.dll", fs.GetEntry($@"{Roaming}\X\sys1.dll")!.Path);
        Assert.Single(fs.EnumerateDirectory($@"{Roaming}\X\System32"));
        Assert.Equal("k"u8.ToArray(), fs.ReadAllBytes($@"{Roaming}\X\System32\k.dll"));
        Assert.True(fs.Log.IsEmpty);
    }

    [Fact]
    public void CreateDirectory_ExistingJunction_WrongEntryType()
    {
        var fs = JunctionWorld();

        AssertKind(IoErrorKind.WrongEntryType, () => fs.CreateDirectory($@"{Roaming}\X"));

        Assert.Equal(ReparsePointKind.Junction, fs.GetEntry($@"{Roaming}\X")!.ReparsePoint!.Kind);
    }

    [Fact]
    public void WriteAllBytesAtomic_TmpIsSymlink_WrongEntryType_TargetOfLinkIntact()
    {
        var fs = JunctionWorld()
            .AddFile(@"C:\data\settings.json", "A")
            .AddSymbolicLink(@"C:\data\settings.json.tmp", @"C:\Windows\sys1.dll", isDirectory: false);

        AssertKind(IoErrorKind.WrongEntryType, () => fs.WriteAllBytesAtomic(@"C:\data\settings.json", "B"u8.ToArray()));

        Assert.Empty(fs.ReadAllBytes(@"C:\Windows\sys1.dll"));
        Assert.Equal("A"u8.ToArray(), fs.ReadAllBytes(@"C:\data\settings.json"));
    }

    // ---- S1-3 / ИС-3: literal paths, "twins" with a trailing '.' or ' ' (S-19) ----

    [Fact]
    public void TrailingDotOrSpace_Twins_AreDistinctEntries()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\ProgramData\Vendor \a.txt").AddFile(@"C:\ProgramData\Vendor\b.txt").AddDirectory(@"C:\ProgramData\x.");

        var names = fs.EnumerateDirectory(@"C:\ProgramData").Select(e => e.Name);
        var paths = fs.EnumerateRecursive(@"C:\ProgramData").Select(e => e.Path);

        Assert.Equal(["Vendor", "Vendor ", "x."], names.Order(StringComparer.Ordinal));
        Assert.Contains(@"C:\ProgramData\Vendor \a.txt", paths);
        Assert.Contains(@"C:\ProgramData\Vendor\b.txt", paths);
    }

    [Theory]
    [InlineData(@"C:\ProgramData\Vendor ")]
    [InlineData(@"C:\ProgramData\Vendor.")]
    [InlineData(@"C:\ProgramData\Vendor \a.txt")]
    [InlineData(@"C:\ProgramData\Vendor.\a.txt")]
    public void TrailingDotOrSpace_AnyOperation_InvalidPath(string path)
    {
        var fs = new FakeFileSystem().AddFile(@"C:\ProgramData\Vendor \a.txt").AddFile(@"C:\ProgramData\Vendor\a.txt").AddDirectory(@"C:\q");
        var calls = new List<Action>
        {
            () => fs.Exists(path),
            () => fs.GetEntry(path),
            () => fs.EnumerateDirectory(path),
            () => fs.EnumerateRecursive(path).ToList(),
            () => fs.TryGetLongPath(path),
            () => fs.ReadAllBytes(path),
            () => fs.CreateDirectory(path),
            () => fs.CreateProtectedDirectory(path, grantUsersRead: false),
            () => fs.SetAttributes(path, FileAttributes.Hidden),
            () => fs.Move(path, @"C:\q\moved"),
            () => fs.Move(@"C:\ProgramData\Vendor\a.txt", path),
            () => fs.DeleteFile(path),
            () => fs.DeleteEmptyDirectory(path),
            () => fs.DeleteReparsePoint(path),
            () => fs.WriteAllBytesAtomic(path, "x"u8.ToArray()),
            () => fs.AppendLine(path, "x"),
        };

        Assert.All(calls, call => AssertKind(IoErrorKind.InvalidPath, call));

        Assert.True(fs.Exists(@"C:\ProgramData\Vendor\a.txt"));
        Assert.All(fs.Log.All, m => Assert.Equal(IoErrorKind.InvalidPath, m.Failure));
    }

    [Fact]
    public void TrailingSpaceTwin_MoveRejected_OtherTwinIntact()
    {
        var fs = new FakeFileSystem()
            .AddFile(@"C:\ProgramData\Vendor \tool.dat", "tool")
            .AddFile(@"C:\ProgramData\Vendor\other.dat", "other")
            .AddDirectory(@"C:\$UninstallerQuarantine");

        AssertKind(IoErrorKind.InvalidPath, () => fs.Move(@"C:\ProgramData\Vendor ", @"C:\$UninstallerQuarantine\1"));

        Assert.True(fs.Exists(@"C:\ProgramData\Vendor\other.dat"));
        Assert.Equal(2, fs.EnumerateDirectory(@"C:\ProgramData").Count);
        Assert.Empty(fs.EnumerateDirectory(@"C:\$UninstallerQuarantine"));
    }

    // ---- Р-7 / R1-2: ReadOnly in deletions ----

    [Fact]
    public void DeleteEmptyDirectoryAndReparsePoint_ReadOnly_AccessDenied_AttributeKept()
    {
        var fs = JunctionWorld().AddDirectory(@"C:\a\empty", FileAttributes.ReadOnly);
        fs.SetAttributes($@"{Roaming}\X", FileAttributes.ReadOnly);

        AssertKind(IoErrorKind.AccessDenied, () => fs.DeleteEmptyDirectory(@"C:\a\empty"));
        AssertKind(IoErrorKind.AccessDenied, () => fs.DeleteReparsePoint($@"{Roaming}\X"));

        Assert.True(fs.GetEntry(@"C:\a\empty")!.Attributes.HasFlag(FileAttributes.ReadOnly));
        Assert.True(fs.GetEntry($@"{Roaming}\X")!.Attributes.HasFlag(FileAttributes.ReadOnly));
        Assert.True(fs.Exists(@"C:\Windows\sys1.dll"));
    }

    [Fact]
    public void LinkAsLastSegment_ContentAndDeleteOpsFailWrongEntryType()
    {
        var fs = JunctionWorld().AddSymbolicLink(@"C:\Data\file.lnk", @"C:\Windows\sys1.dll", isDirectory: false);

        AssertKind(IoErrorKind.WrongEntryType, () => fs.EnumerateDirectory($@"{Roaming}\X"));
        AssertKind(IoErrorKind.WrongEntryType, () => fs.DeleteEmptyDirectory($@"{Roaming}\X"));
        AssertKind(IoErrorKind.WrongEntryType, () => fs.DeleteFile($@"{Roaming}\X"));
        AssertKind(IoErrorKind.WrongEntryType, () => fs.DeleteFile(@"C:\Data\file.lnk"));
        AssertKind(IoErrorKind.WrongEntryType, () => fs.ReadAllBytes(@"C:\Data\file.lnk"));
        AssertKind(IoErrorKind.WrongEntryType, () => fs.AppendLine(@"C:\Data\file.lnk", "x"));
        AssertKind(IoErrorKind.WrongEntryType, () => fs.WriteAllBytesAtomic(@"C:\Data\file.lnk", new byte[] { 1 }));
        AssertKind(IoErrorKind.WrongEntryType, () => fs.EnumerateRecursive($@"{Roaming}\X").ToList());
        Assert.True(fs.Exists(@"C:\Windows\sys1.dll"));
        Assert.Equal(3, fs.EnumerateDirectory(@"C:\Windows").Count);
    }

    [Fact]
    public void DeleteFileOrDirectory_OnRegularEntryOfWrongType_WrongEntryType()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\a\f.txt").AddDirectory(@"C:\a\d");

        AssertKind(IoErrorKind.WrongEntryType, () => fs.DeleteFile(@"C:\a\d"));
        AssertKind(IoErrorKind.WrongEntryType, () => fs.DeleteEmptyDirectory(@"C:\a\f.txt"));
        AssertKind(IoErrorKind.WrongEntryType, () => fs.DeleteReparsePoint(@"C:\a\f.txt"));
        AssertKind(IoErrorKind.WrongEntryType, () => fs.ReadAllBytes(@"C:\a\d"));
    }

    [Fact]
    public void GetEntry_DescribesLinkItself()
    {
        var fs = JunctionWorld();

        var entry = fs.GetEntry($@"{Roaming}\x");

        Assert.NotNull(entry);
        Assert.Equal("X", entry.Name);
        Assert.Equal($@"{Roaming}\X", entry.Path);
        Assert.Equal(0, entry.Length);
        Assert.Equal(ReparsePointInfo.MountPointTag, entry.ReparsePoint!.Tag);
    }

    [Fact]
    public void DanglingSymbolicLink_ExistsAsReparsePoint_PathThroughItIsNotFound()
    {
        var fs = new FakeFileSystem()
            .AddDirectory(@"C:\a")
            .AddSymbolicLink(@"C:\a\dangling", @"C:\nowhere", isDirectory: true)
            .AddJunction(@"C:\a\outside", @"Q:\outside\world");

        Assert.True(fs.Exists(@"C:\a\dangling"));
        Assert.NotNull(fs.GetEntry(@"C:\a\dangling")!.ReparsePoint);
        Assert.False(fs.Exists(@"C:\a\dangling\x"));
        Assert.Null(fs.GetEntry(@"C:\a\outside\x"));
        AssertKind(IoErrorKind.NotFound, () => fs.EnumerateDirectory(@"C:\a\dangling\x"));
        AssertKind(IoErrorKind.LinkInPath, () => fs.DeleteFile(@"C:\a\outside\x"));
        Assert.Equal(2, fs.EnumerateRecursive(@"C:\a").Count());
    }

    [Fact]
    public void RelativeSymbolicLink_ResolvedFromLinkParent()
    {
        var fs = new FakeFileSystem()
            .AddFile(@"C:\app\data\v1\config.json", "{}")
            .AddSymbolicLink(@"C:\app\data\current", "v1", isDirectory: true)
            .AddSymbolicLink(@"C:\app\up", @"..\app\data\.\v1", isDirectory: true);

        Assert.Equal("{}", Encoding.UTF8.GetString(fs.ReadAllBytes(@"C:\app\data\current\config.json")));
        Assert.True(fs.Exists(@"C:\app\up\config.json"));
    }

    [Fact]
    public void LinkCycle_IsOther()
    {
        var fs = new FakeFileSystem()
            .AddDirectory(@"C:\a")
            .AddJunction(@"C:\a\loop", @"C:\a\loop");

        AssertKind(IoErrorKind.Other, () => fs.Exists(@"C:\a\loop\x"));
    }

    [Fact]
    public void MountPointAndOtherReparsePoints_AreNotDescendedByRecursiveWalk()
    {
        var fs = new FakeFileSystem()
            .AddDirectory(@"C:\a")
            .AddReparsePoint(@"C:\a\mnt", new ReparsePointInfo(ReparsePointKind.MountPoint, ReparsePointInfo.MountPointTag, @"\??\Volume{1}\"), isDirectory: true)
            .AddFile(@"C:\a\mnt\inside.txt")
            .AddReparsePoint(@"C:\a\cloud", new ReparsePointInfo(ReparsePointKind.Other, 0x9000001A, null), isDirectory: true)
            .AddFile(@"C:\a\cloud\doc.txt");

        var names = fs.EnumerateRecursive(@"C:\a").Select(e => e.Name).ToList();

        Assert.Equal(["cloud", "mnt"], names);
        Assert.True(fs.Exists(@"C:\a\mnt\inside.txt"));
        AssertKind(IoErrorKind.DirectoryNotEmpty, () => fs.DeleteReparsePoint(@"C:\a\cloud"));
        Assert.True(fs.Exists(@"C:\a\cloud\doc.txt"));
    }

    // ---- AC-7: denied subfolder (S-10) ----

    [Fact]
    public void EnumerateRecursive_DeniedSubfolder_ReturnedWithContentError()
    {
        IFileSystem fs = new FakeFileSystem()
            .AddFile(@"C:\A\B\1.txt")
            .AddFile(@"C:\A\B\2.txt")
            .AddFile(@"C:\A\C\secret.txt")
            .DenyAccess(@"C:\A\C");

        var entries = fs.EnumerateRecursive(@"C:\A").ToList();

        Assert.Equal([@"C:\A\B", @"C:\A\B\1.txt", @"C:\A\B\2.txt", @"C:\A\C"], entries.Select(e => e.Path));
        var denied = entries.Single(e => e.Name == "C");
        Assert.Equal(IoErrorKind.AccessDenied, denied.ContentError);
        Assert.Null(entries.Single(e => e.Name == "B").ContentError);
    }

    [Fact]
    public void DeniedFolder_VisibleInParent_ContentsAndChangesDenied()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\A\C\secret.txt").DenyAccess(@"C:\A\C");

        Assert.True(fs.Exists(@"C:\A\C"));
        Assert.NotNull(fs.GetEntry(@"C:\A\C"));
        AssertKind(IoErrorKind.AccessDenied, () => fs.EnumerateDirectory(@"C:\A\C"));
        AssertKind(IoErrorKind.AccessDenied, () => fs.Exists(@"C:\A\C\secret.txt"));
        AssertKind(IoErrorKind.AccessDenied, () => fs.Exists(@"C:\A\C\missing.txt"));
        AssertKind(IoErrorKind.AccessDenied, () => fs.DeleteFile(@"C:\A\C\secret.txt"));
        AssertKind(IoErrorKind.AccessDenied, () => fs.DeleteEmptyDirectory(@"C:\A\C"));
        AssertKind(IoErrorKind.AccessDenied, () => fs.Move(@"C:\A\C", @"C:\A\D"));
        AssertKind(IoErrorKind.AccessDenied, () => fs.CreateDirectory(@"C:\A\C\new"));
    }

    [Fact]
    public void DeniedFile_ReadIsAccessDenied()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\a\f.txt", "x").DenyAccess(@"C:\a\f.txt");

        AssertKind(IoErrorKind.AccessDenied, () => fs.ReadAllBytes(@"C:\a\f.txt"));
    }

    [Fact]
    public void EnumerateRecursive_InjectedEnumerateFaultOnSubfolder_ContentErrorAndContinues()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\A\B\1.txt").AddFile(@"C:\A\Z.txt");
        fs.InjectFault(FakeFileSystemOperation.EnumerateDirectory, @"c:\a\b", IoErrorKind.Other);

        var entries = fs.EnumerateRecursive(@"C:\A").ToList();

        Assert.Equal([@"C:\A\B", @"C:\A\Z.txt"], entries.Select(e => e.Path));
        Assert.Equal(IoErrorKind.Other, entries[0].ContentError);
    }

    [Fact]
    public void EnumerateRecursive_ErrorsOnRootPath_ThrownOnFirstMoveNext()
    {
        IFileSystem fs = new FakeFileSystem().AddFile(@"C:\a\f.txt").AddFile(@"C:\b\f.txt").DenyAccess(@"C:\a");

        var missing = fs.EnumerateRecursive(@"C:\nope");
        var denied = fs.EnumerateRecursive(@"C:\a");
        var file = fs.EnumerateRecursive(@"C:\b\f.txt");

        AssertKind(IoErrorKind.NotFound, () => missing.ToList());
        AssertKind(IoErrorKind.AccessDenied, () => denied.ToList());
        AssertKind(IoErrorKind.WrongEntryType, () => file.ToList());
    }

    [Fact]
    public void EnumerateRecursive_IsPreOrder()
    {
        IFileSystem fs = new FakeFileSystem()
            .AddFile(@"C:\r\b\x\deep.txt")
            .AddFile(@"C:\r\a.txt")
            .AddDirectory(@"C:\r\c");

        var paths = fs.EnumerateRecursive(@"C:\r").Select(e => e.Path).ToList();

        Assert.Equal([@"C:\r\a.txt", @"C:\r\b", @"C:\r\b\x", @"C:\r\b\x\deep.txt", @"C:\r\c"], paths);
    }

    [Fact]
    public void EnumerateRecursive_FolderDeletedDuringWalk_ContentErrorNotFound()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\r\a.txt").AddFile(@"C:\r\b\c\deep.txt");

        var seen = new List<FileSystemEntry>();
        foreach (var entry in fs.EnumerateRecursive(@"C:\r"))
        {
            seen.Add(entry);
            if (entry.Name == "b")
            {
                fs.DeleteFile(@"C:\r\b\c\deep.txt");
                fs.DeleteEmptyDirectory(@"C:\r\b\c");
            }
        }

        var vanished = Assert.Single(seen, e => e.Name == "c");
        Assert.Equal(IoErrorKind.NotFound, vanished.ContentError);
        Assert.DoesNotContain(seen, e => e.Name == "deep.txt");
    }

    [Fact]
    public void FolderDeletedBetweenEnumerationAndOperation_NotFound()
    {
        var fs = new FakeFileSystem().AddDirectory(@"C:\r\gone");
        var listed = fs.EnumerateDirectory(@"C:\r").Single();
        fs.DeleteEmptyDirectory(@"C:\r\gone");

        AssertKind(IoErrorKind.NotFound, () => fs.DeleteEmptyDirectory(listed.Path));
        AssertKind(IoErrorKind.NotFound, () => fs.EnumerateDirectory(listed.Path));
    }

    // ---- AC-8: busy ----

    [Fact]
    public void BusyFile_MoveAndDelete_FailBusy_FileRemains()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\app\lib.dll", "x").MarkBusy(@"C:\app\lib.dll");

        AssertKind(IoErrorKind.Busy, () => fs.Move(@"C:\app\lib.dll", @"C:\app\lib.old"));
        AssertKind(IoErrorKind.Busy, () => fs.DeleteFile(@"C:\app\lib.dll"));

        Assert.True(fs.Exists(@"C:\app\lib.dll"));
        Assert.False(fs.Exists(@"C:\app\lib.old"));
        Assert.Equal([IoErrorKind.Busy, IoErrorKind.Busy], fs.Log.All.Select(m => m.Failure));
    }

    [Fact]
    public void BusyFile_OtherMutationsBusy_ReadsAllowedUnlessBlocked()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\app\log.txt", "a").MarkBusy(@"C:\app\log.txt");

        AssertKind(IoErrorKind.Busy, () => fs.AppendLine(@"C:\app\log.txt", "b"));
        AssertKind(IoErrorKind.Busy, () => fs.WriteAllBytesAtomic(@"C:\app\log.txt", new byte[] { 1 }));
        // FILE_WRITE_ATTRIBUTES ignores sharing modes (P-01 design, known divergence fixed in the fake): not Busy.
        fs.SetAttributes(@"C:\app\log.txt", FileAttributes.Hidden);
        Assert.Equal(FileAttributes.Hidden, fs.GetEntry(@"C:\app\log.txt")!.Attributes);
        Assert.Equal("a"u8.ToArray(), fs.ReadAllBytes(@"C:\app\log.txt"));

        fs.MarkBusy(@"C:\app\log.txt", blockReads: true);
        AssertKind(IoErrorKind.Busy, () => fs.ReadAllBytes(@"C:\app\log.txt"));

        fs.ReleaseBusy(@"C:\app\log.txt");
        fs.DeleteFile(@"C:\app\log.txt");
        Assert.False(fs.Exists(@"C:\app\log.txt"));
    }

    [Fact]
    public void Move_DirectoryWithBusyFileInside_Busy()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\app\bin\lib.dll").MarkBusy(@"C:\app\bin\lib.dll");

        AssertKind(IoErrorKind.Busy, () => fs.Move(@"C:\app", @"C:\app.old"));

        Assert.True(fs.Exists(@"C:\app\bin\lib.dll"));
        Assert.False(fs.Exists(@"C:\app.old"));
    }

    [Fact]
    public void BusyDirectory_BehavesLikeBusyFile()
    {
        var fs = new FakeFileSystem().AddDirectory(@"C:\app\empty").MarkBusy(@"C:\app\empty");

        AssertKind(IoErrorKind.Busy, () => fs.DeleteEmptyDirectory(@"C:\app\empty"));
        AssertKind(IoErrorKind.Busy, () => fs.Move(@"C:\app\empty", @"C:\app\moved"));
    }

    // ---- AC-9: cross-volume move (S-12) ----

    [Fact]
    public void Move_AcrossVolumes_CrossVolume_NothingChanged()
    {
        var fs = new FakeFileSystem().AddDirectory(@"C:\").AddFile(@"D:\a.txt", "x");

        var error = Assert.Throws<SystemIoException>(() => fs.Move(@"D:\a.txt", @"C:\q\a.txt"));

        Assert.Equal(IoErrorKind.CrossVolume, error.Kind);
        Assert.True(fs.Exists(@"D:\a.txt"));
        Assert.False(fs.Exists(@"C:\q\a.txt"));
        Assert.False(fs.Exists(@"C:\q"));
        var attempt = Assert.Single(fs.Log.All);
        Assert.Equal(MutationKind.Move, attempt.Kind);
        Assert.Equal(@"C:\q\a.txt", attempt.Detail);
        Assert.Equal(IoErrorKind.CrossVolume, attempt.Failure);
    }

    [Fact]
    public void Move_AcrossVolumesWithExistingDestinationFolder_CrossVolume()
    {
        var fs = new FakeFileSystem().AddDirectory(@"C:\q").AddFile(@"D:\a.txt", "x");

        AssertKind(IoErrorKind.CrossVolume, () => fs.Move(@"D:\a.txt", @"C:\q\a.txt"));

        Assert.True(fs.Exists(@"D:\a.txt"));
        Assert.False(fs.Exists(@"C:\q\a.txt"));
    }

    [Fact]
    public void Move_DestinationThroughJunctionToOtherVolume_LinkInPath_NothingChanged()
    {
        // AC-9 via a junction: a mutation never passes a link (ADR-009 p.3), so the junction is refused before any change.
        var fs = new FakeFileSystem()
            .AddDirectory(@"D:\games")
            .AddJunction(@"C:\Users\u\Games", @"D:\games")
            .AddFile(@"C:\Users\u\a.txt", "x");

        AssertKind(IoErrorKind.LinkInPath, () => fs.Move(@"C:\Users\u\a.txt", @"C:\Users\u\Games\a.txt"));

        Assert.True(fs.Exists(@"C:\Users\u\a.txt"));
        Assert.Empty(fs.EnumerateDirectory(@"D:\games"));
    }

    [Fact]
    public void Move_WithinVolume_RenamesAndMovesSubtree()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\app\bin\x.dll", "x").AddDirectory(@"C:\q");

        fs.Move(@"C:\app", @"C:\q\app-1");

        Assert.False(fs.Exists(@"C:\app"));
        Assert.True(fs.Exists(@"C:\q\app-1\bin\x.dll"));
        Assert.Equal("app-1", fs.GetEntry(@"C:\q\APP-1")!.Name);
    }

    [Fact]
    public void Move_LinkItself_TargetUntouched()
    {
        var fs = JunctionWorld();

        fs.Move($@"{Roaming}\X", $@"{Roaming}\X.quarantined");

        Assert.False(fs.Exists($@"{Roaming}\X"));
        Assert.Equal(ReparsePointKind.Junction, fs.GetEntry($@"{Roaming}\X.quarantined")!.ReparsePoint!.Kind);
        Assert.Equal(3, fs.EnumerateDirectory(@"C:\Windows").Count);
    }

    [Fact]
    public void Move_ErrorCases()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\a\f.txt").AddFile(@"C:\a\g.txt").AddDirectory(@"C:\a\d");

        AssertKind(IoErrorKind.AlreadyExists, () => fs.Move(@"C:\a\f.txt", @"C:\a\g.txt"));
        AssertKind(IoErrorKind.NotFound, () => fs.Move(@"C:\a\f.txt", @"C:\nope\f.txt"));
        AssertKind(IoErrorKind.NotFound, () => fs.Move(@"C:\a\missing.txt", @"C:\a\x.txt"));
        AssertKind(IoErrorKind.InvalidPath, () => fs.Move(@"C:\a", @"C:\a\d\a"));

        Assert.True(fs.Exists(@"C:\a\f.txt"));
        Assert.True(fs.Exists(@"C:\a\g.txt"));
    }

    [Fact]
    public void Move_CaseOnlyRename_Allowed()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\a\file.txt");

        fs.Move(@"C:\a\file.txt", @"C:\a\FILE.txt");

        Assert.Equal("FILE.txt", fs.GetEntry(@"C:\a\file.txt")!.Name);
    }

    // ---- AC-10: no recursive delete ----

    [Fact]
    public void DeleteEmptyDirectory_NonEmpty_DirectoryNotEmpty()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\app\sub\f.txt");

        AssertKind(IoErrorKind.DirectoryNotEmpty, () => fs.DeleteEmptyDirectory(@"C:\app"));

        Assert.True(fs.Exists(@"C:\app\sub\f.txt"));
        Assert.Equal(IoErrorKind.DirectoryNotEmpty, Assert.Single(fs.Log.HardDeletions).Failure);
    }

    [Fact]
    public void DeleteEmptyDirectory_Empty_Deleted()
    {
        var fs = new FakeFileSystem().AddDirectory(@"C:\app\empty");

        fs.DeleteEmptyDirectory(@"C:\app\empty");

        Assert.False(fs.Exists(@"C:\app\empty"));
        Assert.True(fs.Exists(@"C:\app"));
    }

    // ---- AC-11: long paths ----

    [Fact]
    public void LongPath300_CreateEnumerateMoveDelete_Succeed()
    {
        var fs = new FakeFileSystem().AddDirectory(@"C:\");
        var folder = @"C:\" + string.Join('\\', Enumerable.Range(0, 10).Select(i => new string((char)('a' + i), 28)));
        var file = folder + @"\file.txt";
        var renamed = folder + @"\renamed.txt";
        Assert.True(file.Length >= 300);

        fs.CreateDirectory(folder);
        fs.AppendLine(file, "x");
        Assert.Equal([file], fs.EnumerateDirectory(folder).Select(e => e.Path));
        Assert.Contains(fs.EnumerateRecursive(@"C:\"), e => e.Path == file);
        fs.Move(file, renamed);
        fs.DeleteFile(renamed);

        Assert.False(fs.Exists(file));
        Assert.False(fs.Exists(renamed));
        Assert.All(fs.Log.All, m => Assert.Null(m.Failure));
    }

    [Fact]
    public void PathOver32767_InvalidPath()
    {
        var fs = new FakeFileSystem();
        var path = @"C:\" + string.Join('\\', Enumerable.Repeat(new string('a', 200), 170));

        AssertKind(IoErrorKind.InvalidPath, () => fs.Exists(path));
    }

    [Theory]
    [InlineData(@"C:\a\b<c")]
    [InlineData(@"C:\a\b?")]
    [InlineData("C:\\a\\b\tc")]
    public void InvalidCharacters_InvalidPath(string path)
    {
        var fs = new FakeFileSystem();

        AssertKind(IoErrorKind.InvalidPath, () => fs.Exists(path));
        AssertKind(IoErrorKind.InvalidPath, () => fs.CreateDirectory(path));
        Assert.Equal(IoErrorKind.InvalidPath, Assert.Single(fs.Log.All).Failure);
    }

    [Fact]
    public void SegmentOver255_InvalidPath()
    {
        var fs = new FakeFileSystem();

        AssertKind(IoErrorKind.InvalidPath, () => fs.Exists(@"C:\" + new string('a', 256)));
    }

    [Theory]
    [InlineData(@"relative\path")]
    [InlineData(@"\rooted\no\drive")]
    [InlineData("C:relative")]
    [InlineData("C:/forward/slash")]
    [InlineData(@"\\?\C:\long")]
    [InlineData(@"C:\a\..\b")]
    [InlineData(@"C:\a\.\b")]
    [InlineData(@"C:\a\\b")]
    [InlineData(@"C:\\")]
    [InlineData(@"\\srv\share\\")]
    [InlineData(@"\\server")]
    public void MalformedPath_ArgumentException(string path)
    {
        var fs = new FakeFileSystem();

        Assert.Throws<ArgumentException>(() => fs.Exists(path));
        Assert.Throws<ArgumentException>(() => fs.DeleteFile(path));
        Assert.Throws<ArgumentException>(() => fs.EnumerateRecursive(path));
        Assert.True(fs.Log.IsEmpty);
    }

    // ---- AC-12: 8.3 names ----

    [Fact]
    public void TryGetLongPath_ShortName_Expanded()
    {
        var fs = new FakeFileSystem()
            .AddDirectory(@"C:\Program Files\Vendor App")
            .AddShortName(@"C:\Program Files", "PROGRA~1")
            .AddShortName(@"C:\Program Files\Vendor App", "VENDOR~1");

        Assert.Equal(@"C:\Program Files\Vendor App", fs.TryGetLongPath(@"C:\PROGRA~1\VENDOR~1"));
        Assert.Equal(@"C:\Program Files\Vendor App", fs.TryGetLongPath(@"c:\progra~1\vendor app"));
    }

    [Fact]
    public void TryGetLongPath_Missing_ReturnsNull()
    {
        var fs = new FakeFileSystem().AddDirectory(@"C:\Program Files");

        Assert.Null(fs.TryGetLongPath(@"C:\NOPE~1"));
    }

    [Fact]
    public void TryGetLongPath_ThroughJunction_KeepsLinkSegment()
    {
        var fs = new FakeFileSystem()
            .AddDirectory(@"D:\Real\Long Folder Name")
            .AddShortName(@"D:\Real\Long Folder Name", "LONGFO~1")
            .AddJunction(@"C:\link", @"D:\Real");

        Assert.Equal(@"C:\link\Long Folder Name", fs.TryGetLongPath(@"C:\LINK\LONGFO~1"));
    }

    // ---- AC-16: atomic write ----

    [Fact]
    public void WriteAllBytesAtomic_FaultBeforeReplace_OriginalIntact()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\data\settings.json", "A");
        fs.InjectFault(FakeFileSystemOperation.AtomicReplace, @"C:\data\settings.json", IoErrorKind.Other);

        AssertKind(IoErrorKind.Other, () => fs.WriteAllBytesAtomic(@"C:\data\settings.json", "B"u8.ToArray()));

        Assert.Equal("A"u8.ToArray(), fs.ReadAllBytes(@"C:\data\settings.json"));
        Assert.Equal("B"u8.ToArray(), fs.ReadAllBytes(@"C:\data\settings.json.tmp"));
        var attempt = Assert.Single(fs.Log.All);
        Assert.Equal(MutationKind.WriteFileAtomic, attempt.Kind);
        Assert.Equal(IoErrorKind.Other, attempt.Failure);
        Assert.Equal(1, fs.CallCount(FakeFileSystemOperation.AtomicWriteTemp));
        Assert.Equal(1, fs.CallCount(FakeFileSystemOperation.AtomicReplace));
    }

    [Fact]
    public void WriteAllBytesAtomic_FaultOnTempWrite_NothingChanged()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\data\settings.json", "A");
        fs.InjectFault(FakeFileSystemOperation.AtomicWriteTemp, @"C:\data\settings.json", IoErrorKind.AccessDenied);

        AssertKind(IoErrorKind.AccessDenied, () => fs.WriteAllBytesAtomic(@"C:\data\settings.json", "B"u8.ToArray()));

        Assert.Equal("A"u8.ToArray(), fs.ReadAllBytes(@"C:\data\settings.json"));
        Assert.False(fs.Exists(@"C:\data\settings.json.tmp"));
        Assert.Equal(0, fs.CallCount(FakeFileSystemOperation.AtomicReplace));
    }

    [Fact]
    public void WriteAllBytesAtomic_Succeeds_ReplacesAndRemovesTemp()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\data\settings.json", "A").AddDirectory(@"C:\data\new");

        fs.WriteAllBytesAtomic(@"C:\data\settings.json", "B"u8.ToArray());
        fs.WriteAllBytesAtomic(@"C:\data\new\journal.json", "C"u8.ToArray());

        Assert.Equal("B"u8.ToArray(), fs.ReadAllBytes(@"C:\data\settings.json"));
        Assert.Equal("C"u8.ToArray(), fs.ReadAllBytes(@"C:\data\new\journal.json"));
        Assert.False(fs.Exists(@"C:\data\settings.json.tmp"));
        Assert.False(fs.Exists(@"C:\data\new\journal.json.tmp"));
        Assert.Equal(2, fs.Log.All.Count(m => m.Kind == MutationKind.WriteFileAtomic && m.Failure is null));
    }

    [Fact]
    public void WriteAllBytesAtomic_MissingParent_NotFound()
    {
        var fs = new FakeFileSystem().AddDirectory(@"C:\data");

        AssertKind(IoErrorKind.NotFound, () => fs.WriteAllBytesAtomic(@"C:\data\nope\x.json", "B"u8.ToArray()));
    }

    // ---- AC-17: append ----

    [Fact]
    public void AppendLine_Twice_BothLinesInOrder_FlushAfterEach()
    {
        var fs = new FakeFileSystem().AddDirectory(@"C:\data");

        fs.AppendLine(@"C:\data\journal.jsonl", "{\"a\":1}");
        fs.AppendLine(@"C:\data\journal.jsonl", "{\"b\":2}");

        Assert.Equal("{\"a\":1}\n{\"b\":2}\n", Encoding.UTF8.GetString(fs.ReadAllBytes(@"C:\data\journal.jsonl")));
        Assert.Equal(
            [MutationKind.AppendLine, MutationKind.FlushToDisk, MutationKind.AppendLine, MutationKind.FlushToDisk],
            fs.Log.All.Select(m => m.Kind));
        Assert.Equal([1L, 2, 3, 4], fs.Log.All.Select(m => m.Sequence));
    }

    [Fact]
    public void AppendLine_WritesUtf8WithoutBom()
    {
        var fs = new FakeFileSystem().AddDirectory(@"C:\data");

        fs.AppendLine(@"C:\data\j.jsonl", "\u00e9");

        Assert.Equal([0xC3, 0xA9, (byte)'\n'], fs.ReadAllBytes(@"C:\data\j.jsonl"));
    }

    [Theory]
    [InlineData("a\nb")]
    [InlineData("a\rb")]
    public void AppendLine_LineBreakInLine_ArgumentException(string line)
    {
        var fs = new FakeFileSystem().AddDirectory(@"C:\data");

        Assert.Throws<ArgumentException>(() => fs.AppendLine(@"C:\data\j.jsonl", line));
        Assert.True(fs.Log.IsEmpty);
    }

    [Fact]
    public void AppendLine_Failure_NoFlushLogged()
    {
        var fs = new FakeFileSystem().AddDirectory(@"C:\data");
        fs.InjectFault(FakeFileSystemOperation.AppendLine, @"C:\data\j.jsonl", IoErrorKind.Other);

        AssertKind(IoErrorKind.Other, () => fs.AppendLine(@"C:\data\j.jsonl", "x"));

        var attempt = Assert.Single(fs.Log.All);
        Assert.Equal(MutationKind.AppendLine, attempt.Kind);
        Assert.Equal(IoErrorKind.Other, attempt.Failure);
        Assert.False(fs.Exists(@"C:\data\j.jsonl"));
    }

    // ---- AC-19: protected directory ----

    [Fact]
    public void CreateProtectedDirectory_WithUsersRead_SecurityRecorded()
    {
        var fs = new FakeFileSystem().AddDirectory(@"C:\ProgramData\Uninstaller");

        fs.CreateProtectedDirectory(@"C:\ProgramData\Uninstaller\Quarantine", grantUsersRead: true);

        var security = fs.GetSecurity(@"C:\ProgramData\Uninstaller\Quarantine");
        Assert.NotNull(security);
        Assert.True(security.InheritanceDisabled);
        Assert.Equal("Administrators", security.Owner);
        Assert.Equal(
            [
                new FakeAccessRule("SYSTEM", FakeAccessRights.FullControl),
                new FakeAccessRule("Administrators", FakeAccessRights.FullControl),
                new FakeAccessRule("Users", FakeAccessRights.ReadAndExecute),
            ],
            security.Rules);
        Assert.True(fs.GetEntry(@"C:\ProgramData\Uninstaller\Quarantine")!.IsDirectory);
        Assert.Equal(MutationKind.CreateProtectedDirectory, Assert.Single(fs.Log.All).Kind);
        Assert.True(fs.GetEntrySecurity(@"C:\ProgramData\Uninstaller\Quarantine")!.DaclProtected);
    }

    [Fact]
    public void CreateProtectedDirectory_Existing_RewritesAcl_WithoutUsers()
    {
        var fs = new FakeFileSystem().AddDirectory(@"C:\ProgramData\Uninstaller");
        fs.CreateProtectedDirectory(@"C:\ProgramData\Uninstaller", grantUsersRead: true);

        fs.CreateProtectedDirectory(@"C:\ProgramData\Uninstaller", grantUsersRead: false);

        Assert.DoesNotContain(fs.GetSecurity(@"C:\ProgramData\Uninstaller")!.Rules, r => r.Principal == "Users");
        Assert.Null(fs.GetSecurity(@"C:\ProgramData"));
    }

    [Fact]
    public void CreateProtectedDirectory_OnLinkOrFileOrMissingParent_Fails()
    {
        var fs = JunctionWorld().AddFile(@"C:\data\f.txt");

        AssertKind(IoErrorKind.WrongEntryType, () => fs.CreateProtectedDirectory($@"{Roaming}\X", grantUsersRead: false));
        AssertKind(IoErrorKind.WrongEntryType, () => fs.CreateProtectedDirectory(@"C:\data\f.txt", grantUsersRead: false));
        AssertKind(IoErrorKind.NotFound, () => fs.CreateProtectedDirectory(@"C:\nope\q", grantUsersRead: false));
        Assert.Null(fs.GetSecurity(@"C:\Windows"));
    }

    // ---- other contract rules ----

    [Fact]
    public void CreateDirectory_CreatesParents_ExistingIsNoOp_FileIsAlreadyExists()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\a\f.txt");

        fs.CreateDirectory(@"C:\a\b\c\d");
        fs.CreateDirectory(@"C:\a\B\c");

        Assert.True(fs.GetEntry(@"C:\a\b\c\d")!.IsDirectory);
        AssertKind(IoErrorKind.AlreadyExists, () => fs.CreateDirectory(@"C:\a\f.txt"));
        // A file as an intermediate segment: the path does not exist (P-01 design, aligned with Platform by the contract set).
        AssertKind(IoErrorKind.NotFound, () => fs.CreateDirectory(@"C:\a\f.txt\sub"));
        AssertKind(IoErrorKind.NotFound, () => fs.CreateDirectory(@"Z:\x"));
    }

    [Fact]
    public void Names_AreCaseInsensitive()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\Users\u\AppData\Roaming\Discord\settings.json", "{}");

        Assert.True(fs.Exists(@"c:\users\U\appdata\roaming\discord\SETTINGS.JSON"));
        Assert.Equal("Discord", fs.GetEntry(@"C:\Users\u\AppData\Roaming\discord")!.Name);
        Assert.Throws<InvalidOperationException>(() => fs.AddDirectory(@"C:\users\u\appdata\roaming\discord\SETTINGS.json"));
    }

    [Fact]
    public void ReadOnlyFile_DeleteAccessDenied_MoveAllowed()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\a\ro.txt");
        fs.SetAttributes(@"C:\a\ro.txt", FileAttributes.ReadOnly);

        AssertKind(IoErrorKind.AccessDenied, () => fs.DeleteFile(@"C:\a\ro.txt"));
        fs.Move(@"C:\a\ro.txt", @"C:\a\ro2.txt");

        Assert.True(fs.GetEntry(@"C:\a\ro2.txt")!.Attributes.HasFlag(FileAttributes.ReadOnly));
    }

    [Fact]
    public void SetAttributes_ActsOnLinkItself_AndRejectsStructuralFlags()
    {
        var fs = JunctionWorld();

        fs.SetAttributes($@"{Roaming}\X", FileAttributes.Hidden | FileAttributes.System);

        var link = fs.GetEntry($@"{Roaming}\X")!;
        Assert.Equal(FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System, link.Attributes);
        Assert.False(fs.GetEntry(@"C:\Windows")!.Attributes.HasFlag(FileAttributes.Hidden));
        Assert.Throws<ArgumentException>(() => fs.SetAttributes($@"{Roaming}\X", FileAttributes.Directory));
        Assert.Throws<ArgumentException>(() => fs.SetAttributes($@"{Roaming}\X", FileAttributes.Normal));
    }

    [Fact]
    public void FileWithoutFlags_ReportsNormal()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\a\f.txt");
        fs.SetAttributes(@"C:\a\f.txt", 0);

        Assert.Equal(FileAttributes.Normal, fs.GetEntry(@"C:\a\f.txt")!.Attributes);
    }

    [Fact]
    public void Entries_HaveSizeAndTimesFromClock()
    {
        var clock = TestClock.Create();
        var fs = new FakeFileSystem(time: clock).AddFile(@"C:\a\f.bin", new byte[] { 1, 2, 3 }).AddSizedFile(@"C:\a\big.bin", 5_000_000_000);
        clock.Advance(TimeSpan.FromHours(1));

        fs.AppendLine(@"C:\a\new.txt", "x");

        Assert.Equal(3, fs.GetEntry(@"C:\a\f.bin")!.Length);
        Assert.Equal(5_000_000_000, fs.GetEntry(@"C:\a\big.bin")!.Length);
        Assert.Equal(0, fs.GetEntry(@"C:\a")!.Length);
        Assert.Equal(TestClock.DefaultStart, fs.GetEntry(@"C:\a\f.bin")!.CreationTimeUtc);
        Assert.Equal(TestClock.DefaultStart.AddHours(1), fs.GetEntry(@"C:\a\new.txt")!.LastWriteTimeUtc);
        Assert.Throws<InvalidOperationException>(() => fs.ReadAllBytes(@"C:\a\big.bin"));
    }

    [Fact]
    public void SetTimes_IsReported()
    {
        var created = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var written = new DateTimeOffset(2021, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var fs = new FakeFileSystem().AddFile(@"C:\a\f.txt").SetTimes(@"C:\a\f.txt", created, written);

        var entry = fs.GetEntry(@"C:\a\f.txt")!;

        Assert.Equal(created, entry.CreationTimeUtc);
        Assert.Equal(written, entry.LastWriteTimeUtc);
    }

    [Fact]
    public void MissingPath_PointReadsFalseOrNull_OthersNotFound()
    {
        IFileSystem fs = new FakeFileSystem().AddDirectory(@"C:\a");

        Assert.False(fs.Exists(@"C:\a\nope"));
        Assert.False(fs.Exists(@"Q:\nope"));
        Assert.Null(fs.GetEntry(@"C:\a\nope\deeper"));
        Assert.Null(fs.TryGetLongPath(@"C:\a\nope"));
        AssertKind(IoErrorKind.NotFound, () => fs.EnumerateDirectory(@"C:\a\nope"));
        AssertKind(IoErrorKind.NotFound, () => fs.ReadAllBytes(@"C:\a\nope"));
        AssertKind(IoErrorKind.NotFound, () => fs.DeleteFile(@"C:\a\nope"));
        AssertKind(IoErrorKind.NotFound, () => fs.DeleteEmptyDirectory(@"C:\a\nope"));
        AssertKind(IoErrorKind.NotFound, () => fs.DeleteReparsePoint(@"C:\a\nope"));
        AssertKind(IoErrorKind.NotFound, () => fs.SetAttributes(@"C:\a\nope", FileAttributes.Hidden));
    }

    [Fact]
    public void InjectedAccessDenied_InExists_IsAnException_NotFalse()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\a\f.txt");
        fs.InjectFault(FakeFileSystemOperation.Exists, @"C:\A\F.TXT", IoErrorKind.AccessDenied, times: 2);

        AssertKind(IoErrorKind.AccessDenied, () => fs.Exists(@"C:\a\f.txt"));
        AssertKind(IoErrorKind.AccessDenied, () => fs.Exists(@"C:\a\f.txt"));
        Assert.True(fs.Exists(@"C:\a\f.txt"));
        Assert.Equal(3, fs.CallCount(FakeFileSystemOperation.Exists));
    }

    [Fact]
    public void InjectedFault_OnMutation_LoggedWithFailure_NothingChanged()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\a\f.txt");
        fs.InjectFault(FakeFileSystemOperation.DeleteFile, @"C:\a\f.txt", IoErrorKind.Busy);

        AssertKind(IoErrorKind.Busy, () => fs.DeleteFile(@"C:\a\f.txt"));

        Assert.True(fs.Exists(@"C:\a\f.txt"));
        var attempt = Assert.Single(fs.Log.HardDeletions);
        Assert.Equal(new Mutation(1, MutationKind.DeleteFile, @"C:\a\f.txt", Failure: IoErrorKind.Busy), attempt);
    }

    [Fact]
    public void UncPaths_Work()
    {
        var fs = new FakeFileSystem().AddFile(@"\\srv\share\dir\a.txt", "x").AddDirectory(@"\\srv\other");

        Assert.True(fs.Exists(@"\\SRV\SHARE\dir\A.TXT"));
        Assert.Equal([@"\\srv\share\dir\a.txt"], fs.EnumerateRecursive(@"\\srv\share\dir").Select(e => e.Path));
        AssertKind(IoErrorKind.CrossVolume, () => fs.Move(@"\\srv\share\dir\a.txt", @"\\srv\other\a.txt"));
    }

    [Fact]
    public void VolumeRoot_CanBeListedButNotDeleted()
    {
        var fs = new FakeFileSystem().AddFile(@"D:\a.txt");

        Assert.True(fs.Exists(@"D:\"));
        Assert.Equal([@"D:\a.txt"], fs.EnumerateDirectory(@"D:\").Select(e => e.Path));
        AssertKind(IoErrorKind.AccessDenied, () => fs.DeleteEmptyDirectory(@"D:\"));
    }

    [Fact]
    public void ReadAllBytes_ReturnsCopy()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\a\f.bin", new byte[] { 1 });

        fs.ReadAllBytes(@"C:\a\f.bin")[0] = 9;

        Assert.Equal([1], fs.ReadAllBytes(@"C:\a\f.bin"));
    }

    [Fact]
    public void LinkAsSetupParent_IsSetupError()
    {
        var fs = JunctionWorld();

        Assert.Throws<InvalidOperationException>(() => fs.AddFile($@"{Roaming}\X\inside.txt"));
        Assert.Throws<InvalidOperationException>(() => fs.MarkBusy(@"C:\nope"));
    }

    /// <summary>AC-5/AC-6 world: Roaming\X is a junction to C:\Windows with three files.</summary>
    private static FakeFileSystem JunctionWorld() =>
        new FakeFileSystem()
            .AddFile(@"C:\Windows\sys1.dll")
            .AddFile(@"C:\Windows\sys2.dll")
            .AddFile(@"C:\Windows\sys3.dll")
            .AddDirectory(Roaming)
            .AddJunction($@"{Roaming}\X", @"C:\Windows");

    /// <summary>Runs one mutating operation whose path goes through the link folder <paramref name="link"/>.</summary>
    private static void RunMutation(FakeFileSystem fs, string operation, string link, string plainFolder)
    {
        switch (operation)
        {
            case "CreateDirectory": fs.CreateDirectory($@"{link}\new"); break;
            case "CreateProtectedDirectory": fs.CreateProtectedDirectory($@"{link}\new", grantUsersRead: false); break;
            case "SetAttributes": fs.SetAttributes($@"{link}\sys1.dll", FileAttributes.Hidden); break;
            case "MoveSource": fs.Move($@"{link}\sys1.dll", $@"{plainFolder}\moved.dll"); break;
            case "MoveDestination": fs.Move($@"{plainFolder}\own.dll", $@"{link}\own.dll"); break;
            case "DeleteFile": fs.DeleteFile($@"{link}\sys1.dll"); break;
            case "DeleteEmptyDirectory": fs.DeleteEmptyDirectory($@"{link}\empty"); break;
            case "DeleteReparsePoint": fs.DeleteReparsePoint($@"{link}\link"); break;
            case "WriteAllBytesAtomic": fs.WriteAllBytesAtomic($@"{link}\sys1.dll", "evil"u8.ToArray()); break;
            case "AppendLine": fs.AppendLine($@"{link}\sys1.dll", "evil"); break;
            default: throw new ArgumentOutOfRangeException(nameof(operation), operation, null);
        }
    }

    /// <summary>Everything observable under a folder: path, attributes, size, protection.</summary>
    private static List<string> Snapshot(FakeFileSystem fs, string folder) =>
        [.. fs.EnumerateRecursive(folder).Select(e => $"{e.Path}|{e.Attributes}|{e.Length}|{fs.GetSecurity(e.Path) is not null}")];

    private static void AssertKind(IoErrorKind kind, Action action) =>
        Assert.Equal(kind, Assert.Throws<SystemIoException>(action).Kind);

    private static void AssertKind(IoErrorKind kind, Func<object?> action) =>
        Assert.Equal(kind, Assert.Throws<SystemIoException>(() => action()).Kind);
}
