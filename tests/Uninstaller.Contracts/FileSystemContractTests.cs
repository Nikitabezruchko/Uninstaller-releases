using System.Text;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Contracts;

/// <summary>
/// F-003 FR-14, AC-15: the IFileSystem behaviour shared by the fake (Core.Tests) and Platform in the S-17 sandbox
/// (Platform.IntegrationTests, normal mode and the FR-21 segment walk). A divergence fails here; the fake is fixed, the
/// contract is never weakened (ADR-009).
/// </summary>
public abstract class FileSystemContractTests(Func<IFileSystemContractWorld> createWorld) : IDisposable
{
    private readonly IFileSystemContractWorld _world = createWorld();

    private IFileSystem Fs => _world.FileSystem;

    public void Dispose()
    {
        _world.Dispose();
        GC.SuppressFinalize(this);
    }

    // ---- links: enumeration and deletion (AC-3, AC-4, AC-5) ----

    [Fact]
    public void EnumerateRecursive_Junction_ReturnedAsLink_NotDescended()
    {
        _world.CreateDirectory(R("target"));
        _world.CreateFile(R(@"target\keep.txt"), Bytes("k"));
        _world.CreateJunction(R("link"), R("target"));

        var entries = Fs.EnumerateRecursive(_world.Root).ToList();

        var link = Assert.Single(entries, e => e.Name == "link");
        Assert.True(link.IsDirectory);
        Assert.Equal(ReparsePointKind.Junction, link.ReparsePoint!.Kind);
        Assert.Equal(R("target"), link.ReparsePoint.Target);
        Assert.Equal(R("link"), link.Path);
        Assert.Contains(entries, e => e.Path == R(@"target\keep.txt"));
        Assert.DoesNotContain(entries, e => e.Path.StartsWith(R(@"link\"), StringComparison.OrdinalIgnoreCase));
        Assert.Equal(3, entries.Count);
    }

    [Fact]
    public void DeleteReparsePoint_Junction_TargetContentIntact()
    {
        _world.CreateDirectory(R("target"));
        _world.CreateFile(R(@"target\keep.txt"), Bytes("k"));
        _world.CreateJunction(R("link"), R("target"));

        Fs.DeleteReparsePoint(R("link"));

        Assert.False(_world.ExistsRaw(R("link")));
        Assert.Equal(Bytes("k"), _world.ReadRaw(R(@"target\keep.txt")));
    }

    [Fact]
    public void DeleteReparsePoint_FileSymlink_TargetIntact()
    {
        _world.CreateFile(R("file.txt"), Bytes("data"));
        SymbolicLinkOrSkip(R("flink"), R("file.txt"), isDirectory: false);

        var entry = Fs.GetEntry(R("flink"));
        Fs.DeleteReparsePoint(R("flink"));

        Assert.Equal(ReparsePointKind.SymbolicLink, entry!.ReparsePoint!.Kind);
        Assert.Equal(R("file.txt"), entry.ReparsePoint.Target);
        Assert.False(_world.ExistsRaw(R("flink")));
        Assert.Equal(Bytes("data"), _world.ReadRaw(R("file.txt")));
    }

    [Fact]
    public void DeleteReparsePoint_DanglingSymlink_Deleted()
    {
        SymbolicLinkOrSkip(R("dangling"), R("missing.txt"), isDirectory: false);

        Assert.True(Fs.Exists(R("dangling")));
        Fs.DeleteReparsePoint(R("dangling"));

        Assert.False(_world.ExistsRaw(R("dangling")));
    }

    // ---- long paths (AC-6) ----

    [Fact]
    public void LongPath300_CreateWriteEnumerateMoveDelete_PathsWithoutPrefix()
    {
        var deep = R(string.Join('\\', Enumerable.Repeat("long-segment-name-0123456789-abcdefghij", 8)));
        Assert.True(deep.Length >= 300);

        Fs.CreateDirectory(deep);
        Fs.WriteAllBytesAtomic(deep + @"\a.txt", Bytes("A"));
        Fs.AppendLine(deep + @"\log.txt", "line");
        var entries = Fs.EnumerateRecursive(_world.Root).ToList();
        Fs.Move(deep + @"\a.txt", deep + @"\b.txt");
        var moved = Fs.GetEntry(deep + @"\b.txt");
        Fs.DeleteFile(deep + @"\b.txt");
        Fs.DeleteFile(deep + @"\log.txt");
        Fs.DeleteEmptyDirectory(deep);

        Assert.Contains(entries, e => e.Path == deep + @"\a.txt");
        Assert.All(entries, e => Assert.False(e.Path.StartsWith(@"\\?\", StringComparison.Ordinal)));
        Assert.Equal(deep + @"\b.txt", moved!.Path);
        Assert.Equal(1, moved.Length);
        Assert.False(Fs.Exists(deep));
    }

    /// <summary>P-01 QA (BUG-003-01): the longest path the contract accepts (32 767) — created, then visible to the queries.</summary>
    [Fact]
    [Trait("Bug", "BUG-003-01")]
    public void MaxLengthPath_CreatedThenVisibleToQueries()
    {
        var path = _world.Root;
        while (path.Length < 32_767)
        {
            var remaining = 32_767 - path.Length - 1;
            path += "\\" + new string('s', remaining > 255 ? (remaining - 255 < 2 ? 200 : 255) : remaining);
        }

        Fs.CreateDirectory(path);

        Assert.True(Fs.Exists(path));
        Assert.NotNull(Fs.GetEntry(path));
        Assert.Empty(Fs.EnumerateDirectory(path));
        Assert.Equal(path, Fs.TryGetLongPath(path));
    }

    // ---- busy (AC-7) ----

    [Fact]
    public void ExclusivelyHeldFile_MoveAndDelete_Busy_FileRemains()
    {
        _world.CreateFile(R("held.txt"), Bytes("x"));

        using (_world.HoldExclusive(R("held.txt")))
        {
            AssertKind(IoErrorKind.Busy, () => Fs.Move(R("held.txt"), R("moved.txt")));
            AssertKind(IoErrorKind.Busy, () => Fs.DeleteFile(R("held.txt")));
        }

        Assert.Equal(Bytes("x"), _world.ReadRaw(R("held.txt")));
        Assert.False(_world.ExistsRaw(R("moved.txt")));
    }

    [Fact]
    public void Move_DirectoryWithOpenFile_Busy()
    {
        _world.CreateDirectory(R("dir"));
        _world.CreateFile(R(@"dir\f.txt"), Bytes("x"));

        using (_world.HoldExclusive(R(@"dir\f.txt")))
        {
            AssertKind(IoErrorKind.Busy, () => Fs.Move(R("dir"), R("dir2")));
        }

        Assert.True(_world.ExistsRaw(R(@"dir\f.txt")));
        Assert.False(_world.ExistsRaw(R("dir2")));
    }

    // ---- cross volume (AC-8) ----

    [Fact]
    public void Move_ToOtherVolume_CrossVolume_NothingCreated()
    {
        if (_world.OtherVolumeRoot is not { } other)
        {
            Assert.Skip("No second local fixed volume on this machine.");
            return;
        }

        var missingParent = other + "UninstallerTests-" + Guid.NewGuid().ToString("N");
        _world.CreateFile(R("a.txt"), Bytes("a"));

        AssertKind(IoErrorKind.CrossVolume, () => Fs.Move(R("a.txt"), missingParent + @"\a.txt"));

        Assert.False(Fs.Exists(missingParent));
        Assert.Equal(Bytes("a"), _world.ReadRaw(R("a.txt")));
    }

    [Fact]
    public void Move_ToUndefinedDriveLetter_CrossVolume()
    {
        var undefined = Enumerable.Range(0, 22).Select(i => $"{(char)('Z' - i)}:\\")
            .First(root => !root.Equals(_world.Root[..3], StringComparison.OrdinalIgnoreCase) && !Fs.Exists(root));
        _world.CreateFile(R("a.txt"), Bytes("a"));

        AssertKind(IoErrorKind.CrossVolume, () => Fs.Move(R("a.txt"), undefined + @"x\a.txt"));

        Assert.True(_world.ExistsRaw(R("a.txt")));
    }

    // ---- 8.3 (AC-9) ----

    [Fact]
    public void TryGetLongPath_ShortName_ReturnsLongPath()
    {
        _world.CreateDirectory(R("Long Directory Name"));
        _world.CreateFile(R(@"Long Directory Name\Long File Name.txt"), Bytes("x"));
        var shortDirectory = _world.TryGetOrCreateShortName(R("Long Directory Name"), out var reason);
        var shortFile = _world.TryGetOrCreateShortName(R(@"Long Directory Name\Long File Name.txt"), out var fileReason);
        if (shortDirectory is null || shortFile is null)
        {
            Assert.Skip(reason ?? fileReason ?? "No 8.3 names.");
            return;
        }

        Assert.Equal(R(@"Long Directory Name\Long File Name.txt"), Fs.TryGetLongPath(R($@"{shortDirectory}\{shortFile}")));
        Assert.Null(Fs.TryGetLongPath(R(@"Long Directory Name\missing.txt")));
    }

    // ---- atomic write, append (AC-11, FR-8) ----

    [Fact]
    public void WriteAllBytesAtomic_ReplacesContent_NoTmpLeft()
    {
        _world.CreateFile(R("f.txt"), Bytes("A"));
        _world.CreateFile(R("new.txt.tmp"), Bytes("stale temp from a crash"));

        Fs.WriteAllBytesAtomic(R("f.txt"), Bytes("B"));
        Fs.WriteAllBytesAtomic(R("new.txt"), Bytes("N"));

        Assert.Equal(Bytes("B"), _world.ReadRaw(R("f.txt")));
        Assert.Equal(Bytes("N"), _world.ReadRaw(R("new.txt")));
        Assert.False(_world.ExistsRaw(R("f.txt.tmp")));
        Assert.False(_world.ExistsRaw(R("new.txt.tmp")));
    }

    [Fact]
    public void AppendLine_Twice_BothLinesInOrder()
    {
        Fs.AppendLine(R("log.jsonl"), "{\"a\":1}");
        Fs.AppendLine(R("log.jsonl"), "{\"b\":2}");

        Assert.Equal(Bytes("{\"a\":1}\n{\"b\":2}\n"), _world.ReadRaw(R("log.jsonl")));
    }

    [Fact]
    public void AppendLine_IntoLinkOrDirectory_WrongEntryType()
    {
        _world.CreateDirectory(R("dir"));
        _world.CreateJunction(R("j"), R("dir"));

        AssertKind(IoErrorKind.WrongEntryType, () => Fs.AppendLine(R("dir"), "x"));
        AssertKind(IoErrorKind.WrongEntryType, () => Fs.AppendLine(R("j"), "x"));

        Assert.Empty(Fs.EnumerateDirectory(R("dir")));
    }

    // ---- intermediate links in mutations (AC-18, FR-15) ----

    [Theory]
    [InlineData("CreateDirectory", false)]
    [InlineData("CreateProtectedDirectory", false)]
    [InlineData("SetAttributes", false)]
    [InlineData("MoveSource", false)]
    [InlineData("MoveDestination", false)]
    [InlineData("DeleteFile", false)]
    [InlineData("DeleteEmptyDirectory", false)]
    [InlineData("DeleteReparsePoint", false)]
    [InlineData("WriteAllBytesAtomic", false)]
    [InlineData("AppendLine", false)]
    [InlineData("CreateDirectory", true)]
    [InlineData("CreateProtectedDirectory", true)]
    [InlineData("SetAttributes", true)]
    [InlineData("MoveSource", true)]
    [InlineData("MoveDestination", true)]
    [InlineData("DeleteFile", true)]
    [InlineData("DeleteEmptyDirectory", true)]
    [InlineData("DeleteReparsePoint", true)]
    [InlineData("WriteAllBytesAtomic", true)]
    [InlineData("AppendLine", true)]
    public void Mutation_ThroughIntermediateLink_LinkInPath_TargetUnchanged(string operation, bool symbolicLink)
    {
        _world.CreateDirectory(R("target"));
        _world.CreateFile(R(@"target\keep.txt"), Bytes("k"));
        _world.CreateDirectory(R(@"target\empty"));
        _world.CreateDirectory(R("outer"));
        _world.CreateDirectory(R("dest"));
        _world.CreateFile(R("src.txt"), Bytes("s"));
        if (symbolicLink)
        {
            SymbolicLinkOrSkip(R(@"outer\link"), R("target"), isDirectory: true);
        }
        else
        {
            _world.CreateJunction(R(@"outer\link"), R("target"));
        }

        var before = Snapshot(R("target"));
        var through = R(@"outer\link");

        Action action = operation switch
        {
            "CreateDirectory" => () => Fs.CreateDirectory(through + @"\new"),
            "CreateProtectedDirectory" => () => Fs.CreateProtectedDirectory(through + @"\new", grantUsersRead: true),
            "SetAttributes" => () => Fs.SetAttributes(through + @"\keep.txt", FileAttributes.Hidden),
            "MoveSource" => () => Fs.Move(through + @"\keep.txt", R(@"dest\keep.txt")),
            "MoveDestination" => () => Fs.Move(R("src.txt"), through + @"\src.txt"),
            "DeleteFile" => () => Fs.DeleteFile(through + @"\keep.txt"),
            "DeleteEmptyDirectory" => () => Fs.DeleteEmptyDirectory(through + @"\empty"),
            "DeleteReparsePoint" => () => Fs.DeleteReparsePoint(through + @"\keep.txt"),
            "WriteAllBytesAtomic" => () => Fs.WriteAllBytesAtomic(through + @"\keep.txt", Bytes("evil")),
            "AppendLine" => () => Fs.AppendLine(through + @"\keep.txt", "evil"),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };

        AssertKind(IoErrorKind.LinkInPath, action);

        Assert.Equal(before, Snapshot(R("target")));
        Assert.Equal(Bytes("k"), _world.ReadRaw(R(@"target\keep.txt")));
        Assert.False(_world.ExistsRaw(R(@"dest\keep.txt")));
        Assert.True(_world.ExistsRaw(R("src.txt")));
    }

    /// <summary>M-1 QA, P-06 safety-1 T-5: the "logs" folder is swapped for a junction after it was listed.</summary>
    [Fact]
    public void DeleteFile_ParentSwappedForJunctionAfterListing_LinkInPath_TargetFileIntact()
    {
        _world.CreateDirectory(R("victim"));
        _world.CreateFile(R(@"victim\app-20200101.log"), Bytes("victim"));
        _world.CreateDirectory(R("logs"));
        _world.CreateFile(R(@"logs\app-20200101.log"), Bytes("mine"));
        var listed = Fs.EnumerateDirectory(R("logs")).Select(e => e.Path).ToList();
        _world.ReplaceWithJunction(R("logs"), R("victim"));

        AssertKind(IoErrorKind.LinkInPath, () => Fs.DeleteFile(Assert.Single(listed)));

        Assert.Equal(Bytes("victim"), _world.ReadRaw(R(@"victim\app-20200101.log")));
    }

    // ---- queries through links (AC-19, FR-19) ----

    [Fact]
    public void Query_ThroughIntermediateJunction_Resolved()
    {
        _world.CreateDirectory(R(@"target\sub"));
        _world.CreateFile(R(@"target\keep.txt"), Bytes("k"));
        _world.CreateFile(R(@"target\sub\x.txt"), Bytes("x"));
        _world.CreateDirectory(R("outer"));
        _world.CreateJunction(R(@"outer\link"), R("target"));

        var entry = Fs.GetEntry(R(@"outer\link\keep.txt"));

        Assert.Equal("keep.txt", entry!.Name);
        Assert.Equal(R(@"outer\link\keep.txt"), entry.Path);
        Assert.True(Fs.Exists(R(@"outer\link\keep.txt")));
        Assert.Equal(Bytes("k"), Fs.ReadAllBytes(R(@"outer\link\keep.txt")));
        Assert.Equal(["x.txt"], Fs.EnumerateDirectory(R(@"outer\link\sub")).Select(e => e.Name));
        Assert.Equal([R(@"outer\link\sub\x.txt")], Fs.EnumerateRecursive(R(@"outer\link\sub")).Select(e => e.Path));
        AssertKind(IoErrorKind.WrongEntryType, () => Fs.EnumerateDirectory(R(@"outer\link")));
    }

    [Fact]
    public void DanglingLink_ExistsTrue_PathThroughItNotFound()
    {
        _world.CreateJunction(R("dl"), R("missing"));

        Assert.True(Fs.Exists(R("dl")));
        Assert.Equal(ReparsePointKind.Junction, Fs.GetEntry(R("dl"))!.ReparsePoint!.Kind);
        Assert.False(Fs.Exists(R(@"dl\x.txt")));
        Assert.Null(Fs.GetEntry(R(@"dl\x.txt")));
        Assert.Null(Fs.TryGetLongPath(R(@"dl\x.txt")));
        AssertKind(IoErrorKind.NotFound, () => Fs.ReadAllBytes(R(@"dl\x.txt")));
        AssertKind(IoErrorKind.NotFound, () => Fs.EnumerateDirectory(R(@"dl\x")));
    }

    // ---- race (AC-20, FR-16) ----

    [Fact]
    public void Race_FolderReplacedWithJunctionAfterGetEntry_MoveFailsLinkInPath()
    {
        _world.CreateFile(R(@"src\data\a.txt"), Bytes("mine"));
        _world.CreateFile(R(@"victim\a.txt"), Bytes("foreign"));
        _world.CreateFile(R(@"victim\v.txt"), Bytes("v"));
        _world.CreateDirectory(R("dst"));
        Assert.NotNull(Fs.GetEntry(R(@"src\data")));

        _world.ReplaceWithJunction(R(@"src\data"), R("victim"));

        AssertKind(IoErrorKind.LinkInPath, () => Fs.Move(R(@"src\data\a.txt"), R(@"dst\a.txt")));
        Assert.Equal(Bytes("foreign"), _world.ReadRaw(R(@"victim\a.txt")));
        Assert.Equal(Bytes("v"), _world.ReadRaw(R(@"victim\v.txt")));
        Assert.False(_world.ExistsRaw(R(@"dst\a.txt")));
    }

    // ---- trailing dot / space twins (AC-21, FR-20) ----

    [Fact]
    public void TrailingDotSpaceTwins_EnumeratedAsDistinct()
    {
        CreateTwins();

        var names = Fs.EnumerateDirectory(_world.Root).Select(e => e.Name).ToList();
        var recursive = Fs.EnumerateRecursive(_world.Root).Select(e => e.Path).ToList();

        Assert.Equal(["x", "x ", "y", "y."], names.Order(StringComparer.Ordinal));
        Assert.Contains(R(@"x \f.txt"), recursive);
        Assert.Contains(R(@"y.\f.txt"), recursive);
    }

    [Theory]
    [InlineData("Exists")]
    [InlineData("GetEntry")]
    [InlineData("EnumerateDirectory")]
    [InlineData("EnumerateRecursive")]
    [InlineData("TryGetLongPath")]
    [InlineData("ReadAllBytes")]
    [InlineData("CreateDirectory")]
    [InlineData("CreateProtectedDirectory")]
    [InlineData("SetAttributes")]
    [InlineData("Move")]
    [InlineData("DeleteFile")]
    [InlineData("DeleteEmptyDirectory")]
    [InlineData("DeleteReparsePoint")]
    [InlineData("WriteAllBytesAtomic")]
    [InlineData("AppendLine")]
    public void TrailingDotSpace_AnyOperation_InvalidPath(string operation)
    {
        CreateTwins();
        _world.CreateFile(R("ok.txt"), Bytes("ok"));
        var before = Snapshot(_world.Root);

        foreach (var path in new[] { R(@"x \f.txt"), R("x "), R(@"y.\f.txt"), R("y.") })
        {
            Action action = operation switch
            {
                "Exists" => () => Fs.Exists(path),
                "GetEntry" => () => Fs.GetEntry(path),
                "EnumerateDirectory" => () => Fs.EnumerateDirectory(path),
                "EnumerateRecursive" => () => Fs.EnumerateRecursive(path).ToList(),
                "TryGetLongPath" => () => Fs.TryGetLongPath(path),
                "ReadAllBytes" => () => Fs.ReadAllBytes(path),
                "CreateDirectory" => () => Fs.CreateDirectory(path),
                "CreateProtectedDirectory" => () => Fs.CreateProtectedDirectory(path, grantUsersRead: false),
                "SetAttributes" => () => Fs.SetAttributes(path, FileAttributes.Hidden),
                "Move" => () => Fs.Move(path, R("moved")),
                "DeleteFile" => () => Fs.DeleteFile(path),
                "DeleteEmptyDirectory" => () => Fs.DeleteEmptyDirectory(path),
                "DeleteReparsePoint" => () => Fs.DeleteReparsePoint(path),
                "WriteAllBytesAtomic" => () => Fs.WriteAllBytesAtomic(path, Bytes("evil")),
                "AppendLine" => () => Fs.AppendLine(path, "evil"),
                _ => throw new ArgumentOutOfRangeException(nameof(operation)),
            };

            AssertKind(IoErrorKind.InvalidPath, action);
            if (operation == "Move")
            {
                AssertKind(IoErrorKind.InvalidPath, () => Fs.Move(R("ok.txt"), path + "2."));
            }
        }

        Assert.Equal(before, Snapshot(_world.Root));
    }

    // ---- M-1 QA: multi-link files must never be modified through a planted name (P-02 safety-1 O-1 / T-1) ----

    [Fact]
    [Trait("Bug", "BUG-M1-01")]
    public void WriteAllBytesAtomic_ExistingTmpIsHardLink_WrongEntryType_VictimAndTargetUntouched()
    {
        _world.CreateFile(R("victim.dat"), Bytes("VICTIM"));
        _world.CreateFile(R("f.txt"), Bytes("OLD"));
        _world.CreateHardLink(R("f.txt.tmp"), R("victim.dat"));

        AssertKind(IoErrorKind.WrongEntryType, () => Fs.WriteAllBytesAtomic(R("f.txt"), Bytes("settings-json")));

        Assert.Equal(Bytes("VICTIM"), _world.ReadRaw(R("victim.dat")));
        Assert.Equal(Bytes("OLD"), _world.ReadRaw(R("f.txt")));
        Assert.Equal(Bytes("VICTIM"), _world.ReadRaw(R("f.txt.tmp")));
    }

    [Fact]
    [Trait("Bug", "BUG-M1-01")]
    public void AppendLine_HardLinkedFile_WrongEntryType_VictimUntouched()
    {
        _world.CreateFile(R("victim.dat"), Bytes("VICTIM"));
        _world.CreateHardLink(R("2026-12.jsonl"), R("victim.dat"));

        AssertKind(IoErrorKind.WrongEntryType, () => Fs.AppendLine(R("2026-12.jsonl"), "{\"evil\":1}"));

        Assert.Equal(Bytes("VICTIM"), _world.ReadRaw(R("victim.dat")));
        Assert.Equal(Bytes("VICTIM"), _world.ReadRaw(R("2026-12.jsonl")));
    }

    /// <summary>R1-1: a hard-linked target is replaced by rename; the other name keeps its content.</summary>
    [Fact]
    public void WriteAllBytesAtomic_TargetIsHardLink_ReplacedByRename_VictimUntouched()
    {
        _world.CreateFile(R("victim.dat"), Bytes("VICTIM"));
        _world.CreateHardLink(R("f.txt"), R("victim.dat"));

        Fs.WriteAllBytesAtomic(R("f.txt"), Bytes("NEW"));

        Assert.Equal(Bytes("NEW"), _world.ReadRaw(R("f.txt")));
        Assert.Equal(Bytes("VICTIM"), _world.ReadRaw(R("victim.dat")));
        Assert.False(_world.ExistsRaw(R("f.txt.tmp")));
    }

    // ---- last segment is a link / read-only (AC-22, AC-23, FR-18) ----

    [Fact]
    public void WriteAllBytesAtomic_TmpIsSymlink_WrongEntryType_OtherUntouched()
    {
        _world.CreateFile(R("f.txt"), Bytes("F"));
        _world.CreateFile(R("other.txt"), Bytes("O"));
        SymbolicLinkOrSkip(R("f.txt.tmp"), R("other.txt"), isDirectory: false);

        AssertKind(IoErrorKind.WrongEntryType, () => Fs.WriteAllBytesAtomic(R("f.txt"), Bytes("B")));

        Assert.Equal(Bytes("O"), _world.ReadRaw(R("other.txt")));
        Assert.Equal(Bytes("F"), _world.ReadRaw(R("f.txt")));
    }

    [Fact]
    public void WriteAllBytesAtomic_TargetIsJunction_WrongEntryType()
    {
        _world.CreateDirectory(R("t"));
        _world.CreateJunction(R("j"), R("t"));

        AssertKind(IoErrorKind.WrongEntryType, () => Fs.WriteAllBytesAtomic(R("j"), Bytes("B")));

        Assert.Empty(Fs.EnumerateDirectory(R("t")));
    }

    [Fact]
    public void DeleteEmptyDirectory_ReadOnly_AccessDenied_AttributeKept()
    {
        _world.CreateDirectory(R("ro"));
        _world.SetAttributes(R("ro"), FileAttributes.ReadOnly);

        AssertKind(IoErrorKind.AccessDenied, () => Fs.DeleteEmptyDirectory(R("ro")));

        Assert.True(_world.ExistsRaw(R("ro")));
        Assert.True(_world.AttributesRaw(R("ro")).HasFlag(FileAttributes.ReadOnly));
    }

    [Fact]
    public void DeleteReparsePoint_ReadOnly_AccessDenied_AttributeKept()
    {
        _world.CreateDirectory(R("t"));
        _world.CreateJunction(R("j"), R("t"));
        _world.SetAttributes(R("j"), FileAttributes.ReadOnly);

        AssertKind(IoErrorKind.AccessDenied, () => Fs.DeleteReparsePoint(R("j")));

        Assert.True(_world.ExistsRaw(R("j")));
        Assert.True(_world.AttributesRaw(R("j")).HasFlag(FileAttributes.ReadOnly));
    }

    [Fact]
    public void DeleteFile_ReadOnly_AccessDenied()
    {
        _world.CreateFile(R("ro.txt"), Bytes("x"));
        _world.SetAttributes(R("ro.txt"), FileAttributes.ReadOnly);

        AssertKind(IoErrorKind.AccessDenied, () => Fs.DeleteFile(R("ro.txt")));

        Assert.True(_world.ExistsRaw(R("ro.txt")));
    }

    [Fact]
    public void DeleteFileOrDirectory_OnLink_WrongEntryType_TargetIntact()
    {
        _world.CreateDirectory(R("t"));
        _world.CreateJunction(R("j"), R("t"));

        AssertKind(IoErrorKind.WrongEntryType, () => Fs.DeleteFile(R("j")));
        AssertKind(IoErrorKind.WrongEntryType, () => Fs.DeleteEmptyDirectory(R("j")));
        AssertKind(IoErrorKind.WrongEntryType, () => Fs.EnumerateDirectory(R("j")));
        AssertKind(IoErrorKind.WrongEntryType, () => Fs.DeleteReparsePoint(R("t")));

        Assert.True(_world.ExistsRaw(R("j")));
        Assert.True(_world.ExistsRaw(R("t")));
    }

    [Fact]
    public void CreateDirectory_OnExistingJunction_WrongEntryType()
    {
        _world.CreateDirectory(R("t"));
        _world.CreateJunction(R("j"), R("t"));
        _world.CreateFile(R("file"), Bytes("f"));

        AssertKind(IoErrorKind.WrongEntryType, () => Fs.CreateDirectory(R("j")));
        AssertKind(IoErrorKind.AlreadyExists, () => Fs.CreateDirectory(R("file")));
        AssertKind(IoErrorKind.NotFound, () => Fs.CreateDirectory(R(@"file\sub")));
        Fs.CreateDirectory(R("t"));
        Fs.CreateDirectory(R(@"a\b\c"));

        Assert.True(_world.ExistsRaw(R(@"a\b\c")));
        Assert.Empty(Fs.EnumerateDirectory(R("t")));
    }

    [Fact]
    public void Move_DestinationIsDanglingLink_AlreadyExists_SourceRemains()
    {
        _world.CreateFile(R("s.txt"), Bytes("s"));
        _world.CreateJunction(R("dl"), R("missing"));

        AssertKind(IoErrorKind.AlreadyExists, () => Fs.Move(R("s.txt"), R("dl")));

        Assert.Equal(Bytes("s"), _world.ReadRaw(R("s.txt")));
        Assert.True(_world.ExistsRaw(R("dl")));
    }

    [Fact]
    public void Move_ExistingOrInsideSource_Refused_RenameAndLinkMoveWork()
    {
        _world.CreateFile(R("a.txt"), Bytes("a"));
        _world.CreateFile(R("b.txt"), Bytes("b"));
        _world.CreateDirectory(R(@"d\sub"));
        _world.CreateDirectory(R("t"));
        _world.CreateJunction(R("j"), R("t"));

        AssertKind(IoErrorKind.AlreadyExists, () => Fs.Move(R("a.txt"), R("b.txt")));
        AssertKind(IoErrorKind.InvalidPath, () => Fs.Move(R("d"), R(@"d\sub\d2")));
        AssertKind(IoErrorKind.NotFound, () => Fs.Move(R("missing.txt"), R("c.txt")));
        AssertKind(IoErrorKind.NotFound, () => Fs.Move(R("a.txt"), R(@"missing\a.txt")));
        Fs.Move(R("a.txt"), R(@"d\a2.txt"));
        Fs.Move(R("j"), R(@"d\j2"));

        Assert.Equal(Bytes("a"), _world.ReadRaw(R(@"d\a2.txt")));
        Assert.Equal(ReparsePointKind.Junction, Fs.GetEntry(R(@"d\j2"))!.ReparsePoint!.Kind);
        Assert.True(_world.ExistsRaw(R("t")));
    }

    /// <summary>Destination inside the source is refused literally, before anything is opened (also when the source is
    /// missing); the same path in another case is a rename of the source itself, not "inside".</summary>
    [Fact]
    public void Move_InsideSourceLiteral_InvalidPathFirst_CaseOnlyRenameWorks()
    {
        _world.CreateFile(R("file.txt"), Bytes("f"));
        _world.CreateDirectory(R("D"));

        AssertKind(IoErrorKind.InvalidPath, () => Fs.Move(R("missing"), R(@"missing\x")));
        AssertKind(IoErrorKind.InvalidPath, () => Fs.Move(R("D"), R(@"d\x")));
        Fs.Move(R("file.txt"), R("FILE.txt"));

        Assert.Equal("FILE.txt", Fs.GetEntry(R("file.txt"))!.Name);
        Assert.Equal(Bytes("f"), _world.ReadRaw(R("FILE.txt")));
    }

    [Fact]
    public void SetAttributes_ActsOnEntryItself_GetEntryDescribesIt()
    {
        _world.CreateFile(R("f.txt"), Bytes("12345"));
        _world.CreateDirectory(R("t"));
        _world.CreateJunction(R("j"), R("t"));

        Fs.SetAttributes(R("f.txt"), FileAttributes.Hidden | FileAttributes.ReadOnly);
        Fs.SetAttributes(R("j"), FileAttributes.Hidden);
        var file = Fs.GetEntry(R("F.TXT"));

        Assert.Equal(R("f.txt"), file!.Path);
        Assert.Equal(5, file.Length);
        Assert.Equal(FileAttributes.Hidden | FileAttributes.ReadOnly, file.Attributes);
        Assert.True(_world.AttributesRaw(R("j")).HasFlag(FileAttributes.Hidden));
        Assert.False(_world.AttributesRaw(R("t")).HasFlag(FileAttributes.Hidden));
        Fs.SetAttributes(R("f.txt"), 0);
        Assert.Equal(FileAttributes.Normal, Fs.GetEntry(R("f.txt"))!.Attributes);
    }

    // ---- case-sensitive directories (AC-31, FR-28) ----

    [Fact]
    public void CaseSensitiveDirectory_NamesDifferingInCase_AreDistinct()
    {
        if (!_world.TryCreateCaseSensitiveDirectory(R("cs"), out var reason))
        {
            Assert.Skip(reason ?? "Case-sensitive directories are not available.");
            return;
        }

        _world.CreateFile(R(@"cs\a.txt"), Bytes("lower"));
        _world.CreateFile(R(@"cs\A.txt"), Bytes("upper"));

        var names = Fs.EnumerateDirectory(R("cs")).Select(e => e.Name).Order(StringComparer.Ordinal).ToList();
        var upper = Fs.ReadAllBytes(R(@"cs\A.txt"));
        Fs.DeleteFile(R(@"cs\A.txt"));

        Assert.Equal(["A.txt", "a.txt"], names);
        Assert.Equal(Bytes("upper"), upper);
        Assert.Equal(Bytes("lower"), _world.ReadRaw(R(@"cs\a.txt")));
        Assert.False(_world.ExistsRaw(R(@"cs\A.txt")));
    }

    // ---- P-02: entry security and create-only protected directory ----

    [Fact]
    public void GetEntrySecurity_Missing_Null_FileOneLink_HardLinkTwo_OpenDirectoryNotOnlyAdministrators()
    {
        _world.CreateFile(R("a.txt"), Bytes("a"));
        _world.CreateHardLink(R("b.txt"), R("a.txt"));
        _world.CreateFile(R("c.txt"), Bytes("c"));
        _world.CreateDirectory(R("dir"));

        Assert.Null(Fs.GetEntrySecurity(R("missing")));
        Assert.Null(Fs.GetEntrySecurity(R(@"missing\deeper")));
        Assert.Equal(1, Fs.GetEntrySecurity(R("c.txt"))!.HardLinkCount);
        Assert.Equal(2, Fs.GetEntrySecurity(R("a.txt"))!.HardLinkCount);
        Assert.Equal(2, Fs.GetEntrySecurity(R("b.txt"))!.HardLinkCount);
        var directory = Fs.GetEntrySecurity(R("dir"))!;
        Assert.StartsWith("S-1-", directory.OwnerSid, StringComparison.Ordinal);
        Assert.Equal(1, directory.HardLinkCount);

        // A test folder of the current user: the user may write into it, and it inherits its ACL.
        Assert.False(directory.OnlyAdministratorsCanWrite);
        Assert.False(directory.DaclProtected);
    }

    // ---- P-13: object identity (F-002 design Р-2, F-038 FR-5) ----

    [Fact]
    public void GetObjectIdentity_Missing_Null_HardLinks_SameIdTwoLinks_LinkIsItself()
    {
        _world.CreateFile(R("a.txt"), Bytes("a"));
        _world.CreateHardLink(R("b.txt"), R("a.txt"));
        _world.CreateFile(R("c.txt"), Bytes("c"));
        _world.CreateDirectory(R("target"));
        _world.CreateJunction(R("link"), R("target"));

        Assert.Null(Fs.GetObjectIdentity(R("missing")));
        Assert.Null(Fs.GetObjectIdentity(R(@"missing\deeper")));
        var a = Fs.GetObjectIdentity(R("a.txt"))!;
        var b = Fs.GetObjectIdentity(R("b.txt"))!;
        var c = Fs.GetObjectIdentity(R("c.txt"))!;
        Assert.Equal((2, 2, 1), (a.HardLinkCount, b.HardLinkCount, c.HardLinkCount));
        Assert.Equal(a.FileId, b.FileId);
        Assert.NotEqual(a.FileId, c.FileId);
        Assert.Equal(a.VolumeSerialNumber, c.VolumeSerialNumber);
        var link = Fs.GetObjectIdentity(R("link"))!;
        Assert.NotEqual(Fs.GetObjectIdentity(R("target"))!.FileId, link.FileId);
        Assert.Equal(1, link.HardLinkCount);
    }

    [Fact]
    public void GetEntrySecurity_Junction_DescribesTheLinkItself()
    {
        _world.CreateDirectory(R("target"));
        _world.CreateJunction(R("link"), R("target"));

        var link = Fs.GetEntrySecurity(R("link"));

        Assert.NotNull(link);
        Assert.Null(Fs.GetEntrySecurity(R(@"link\missing")));
    }

    [Fact]
    public void CreateNewProtectedDirectory_AnythingExists_AlreadyExists_NothingChanged()
    {
        _world.CreateDirectory(R("dir"));
        _world.CreateFile(R(@"dir\keep.txt"), Bytes("k"));
        _world.CreateFile(R("file"), Bytes("f"));
        _world.CreateDirectory(R("target"));
        _world.CreateJunction(R("link"), R("target"));
        var before = Fs.GetEntrySecurity(R("dir"));

        AssertKind(IoErrorKind.AlreadyExists, () => Fs.CreateNewProtectedDirectory(R("dir"), grantUsersRead: true));
        AssertKind(IoErrorKind.AlreadyExists, () => Fs.CreateNewProtectedDirectory(R("file"), grantUsersRead: true));
        AssertKind(IoErrorKind.AlreadyExists, () => Fs.CreateNewProtectedDirectory(R("link"), grantUsersRead: true));

        Assert.Equal(before, Fs.GetEntrySecurity(R("dir")));
        Assert.Equal(Bytes("k"), _world.ReadRaw(R(@"dir\keep.txt")));
        Assert.Equal(Bytes("f"), _world.ReadRaw(R("file")));
        Assert.True(Fs.GetEntry(R("link"))!.IsReparsePoint);
        Assert.Empty(Fs.EnumerateDirectory(R("target")));
    }

    [Fact]
    public void CreateNewProtectedDirectory_MissingParent_NotFound_LinkInPath_NothingCreated()
    {
        _world.CreateDirectory(R("target"));
        _world.CreateJunction(R("link"), R("target"));

        AssertKind(IoErrorKind.NotFound, () => Fs.CreateNewProtectedDirectory(R(@"missing\new"), grantUsersRead: true));
        AssertKind(IoErrorKind.LinkInPath, () => Fs.CreateNewProtectedDirectory(R(@"link\new"), grantUsersRead: true));

        Assert.False(_world.ExistsRaw(R(@"missing")));
        Assert.Empty(Fs.EnumerateDirectory(R("target")));
    }

    // ---- helpers ----

    private string R(string relative) => _world.Root + "\\" + relative;

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    private void SymbolicLinkOrSkip(string path, string target, bool isDirectory)
    {
        if (!_world.TryCreateSymbolicLink(path, target, isDirectory, out var reason))
        {
            Assert.Skip(reason ?? "Symbolic links cannot be created here.");
        }
    }

    /// <summary>x, "x ", y, "y." each with f.txt — created through the extended prefix (real) / setup (fake).</summary>
    private void CreateTwins()
    {
        foreach (var name in new[] { "x", "x ", "y", "y." })
        {
            _world.CreateDirectory(R(name));
            _world.CreateFile(R(name + @"\f.txt"), Bytes("content of " + name));
        }
    }

    /// <summary>Paths, kinds, sizes and attributes of everything under path (queries only from a valid root).</summary>
    private List<string> Snapshot(string path) =>
        [.. Fs.EnumerateRecursive(path)
            .Select(e => $"{e.Path}|{e.IsDirectory}|{e.Length}|{e.Attributes & ~FileAttributes.Archive}|{e.ReparsePoint?.Kind}")
            .Order(StringComparer.Ordinal)];

    private static void AssertKind(IoErrorKind kind, Action action)
    {
        var error = Assert.Throws<SystemIoException>(action);
        Assert.Equal(kind, error.Kind);
    }
}
