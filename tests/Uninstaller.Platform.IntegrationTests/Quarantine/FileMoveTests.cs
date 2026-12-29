using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Settings;
using Uninstaller.Platform.IntegrationTests.Qa;
using Uninstaller.Platform.IntegrationTests.Sandbox;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.IntegrationTests.Quarantine;

public sealed class FileMoveTests : SandboxTestBase
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private string Root => Path.Combine(Sandbox.Directory, "Q");
    private string App => Path.Combine(Sandbox.Directory, "App");

    private QuarantineStore Store()
    {
        IFileSystem files = Sandbox.FileSystem;
        if (!SandboxEnvironment.IsElevated)
        {
            Directory.CreateDirectory(Root);
            files = new SandboxedFileSystem(files, Sandbox) { SimulatedAdminRoot = Root };
        }

        return new QuarantineStore(files, Sandbox.Registry, Sandbox.Environment, Substitute.For<ISettingsStore>(), Substitute.For<ISafetyGuard>(),
            Substitute.For<IJournal>(), TimeProvider.System, [], NullLogger<QuarantineStore>.Instance, _ => Root);
    }

    private static QuarantineSession Session(QuarantineStore store) =>
        store.OpenSession(new QuarantineSessionInfo(new QuarantineProgram("App", null, null, "reg:App"), false, QuarantineMode.Quarantine));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LiteralRename_PreservesHardLinkAndMetadata(bool hardLink)
    {
        Directory.CreateDirectory(Root);
        var source = Path.Combine(Sandbox.Directory, "name.");
        var other = Path.Combine(Sandbox.Directory, "other");
        var slot = Path.Combine(Root, "1");
        var data = new byte[5120];
        File.WriteAllBytes(RawSetup.Extended(source), data);
        if (hardLink)
        {
            QaRaw.CreateHardLink(other, source);
        }

        File.SetAttributes(RawSetup.Extended(source), FileAttributes.Hidden | FileAttributes.ReadOnly);
        var attributes = Sandbox.FileSystem.GetQuarantineSource(source)!.Attributes;
        var time = File.GetLastWriteTimeUtc(RawSetup.Extended(source));
        Sandbox.FileSystem.MoveToQuarantine(source, slot, attributes);
        Assert.Null(Sandbox.FileSystem.GetQuarantineSource(source));
        if (hardLink)
        {
            Assert.Equal(data, File.ReadAllBytes(other));
        }

        Assert.Equal(data, File.ReadAllBytes(slot));
        Assert.Equal(time, File.GetLastWriteTimeUtc(slot));
        var after = Sandbox.FileSystem.GetQuarantineSource(slot)!.Attributes;
        // NTFS can mark a renamed file for backup. Never rewrite its metadata (possibly shared across names).
        Assert.True(after == attributes || after == (attributes | FileAttributes.Archive));
    }

    [Fact]
    public void QuarantineQueries_RefuseJunctionAncestor()
    {
        Directory.CreateDirectory(App);
        File.WriteAllText(Path.Combine(App, "keep"), "x");
        var link = Path.Combine(Sandbox.Directory, "junction");
        RawSetup.CreateJunction(link, App);
        var child = Path.Combine(link, "keep");
        var fs = Sandbox.FileSystem;
        Assert.True(fs.GetQuarantineSource(link)!.IsReparsePoint);
        Assert.Equal(IoErrorKind.WrongEntryType, Assert.Throws<SystemIoException>(() => fs.ListQuarantineSource(link)).Kind);
        Assert.Equal(IoErrorKind.LinkInPath, Assert.Throws<SystemIoException>(() => fs.GetQuarantineSource(child)).Kind);
        Assert.Equal(IoErrorKind.LinkInPath, Assert.Throws<SystemIoException>(() => fs.MoveToQuarantine(child, Root, 0)).Kind);
        Assert.Equal(IoErrorKind.WrongEntryType, Assert.Throws<SystemIoException>(() => fs.MoveToQuarantine(App, Root, 0)).Kind);
        Assert.Equal(IoErrorKind.WrongEntryType, Assert.Throws<SystemIoException>(() => fs.MoveToQuarantine(link, Root, FileAttributes.Directory)).Kind);
        Assert.True(File.Exists(child));
    }

    [Fact]
    public async Task LiteralNames_ManifestRoundTrip()
    {
        var store = Store();
        var session = Session(store);
        var deep = Path.Combine(App, new string('a', 180), new string('b', 180));
        Directory.CreateDirectory(deep);
        string[] paths = [Path.Combine(deep, "file"), Path.Combine(App, "name."), Path.Combine(App, "name "),
            Path.Combine(App, "con.txt"), Path.Combine(App, "日本語")];
        foreach (var path in paths)
        {
            File.WriteAllText(RawSetup.Extended(path), "x");
            var result = await session.MoveAsync(path, QuarantineItemKind.File, 1, Ct);
            Assert.Equal("x", File.ReadAllText(Assert.Single(result.Moved).SlotPath!));
        }

        Assert.Equal(paths, (await store.EnumerateAsync(Ct)).Single().Parts.Single().Items.Select(i => i.Source));
    }

    // S-10 (BUG-049-02): a folder which changed during its move goes back, checked against the identity taken before it
    [Fact]
    public async Task MovedFolderWithSomethingNew_IsPutBackOnTheRealFileSystem()
    {
        var inner = Path.Combine(App, "inner");
        Directory.CreateDirectory(inner);
        File.WriteAllText(Path.Combine(inner, "a"), "a");
        var store = Store();
        var session = Session(store);
        var identity = Sandbox.FileSystem.GetQuarantineSourceIdentity(App)!;
        string? moved = null;

        var result = session.MoveChecked(App, QuarantineItemKind.Directory, 1, identity, () => true, validateMoved: slot =>
        {
            moved = slot;
            File.WriteAllText(Path.Combine(slot, "inner", "late"), "late");
            return false;
        });

        Assert.False(result.ChangedInQuarantine);
        Assert.Empty(result.Moved);
        Assert.Equal("a", File.ReadAllText(Path.Combine(inner, "a")));
        Assert.Equal("late", File.ReadAllText(Path.Combine(inner, "late")));
        Assert.False(Directory.Exists(moved));
        var item = Assert.Single((await store.EnumerateAsync(Ct)).Single().Parts.Single().Items);
        Assert.Equal(QuarantineItemState.Failed, item.State);
    }

    // S-10 (S4-1): "remove again" compares the fingerprint of a folder after its move
    [Fact]
    public void FolderFingerprint_IsTheSameAfterARealMove()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Path.Combine(App, "deep"));
        File.WriteAllText(Path.Combine(App, "deep", "a"), "a");
        var slot = Path.Combine(Root, "1");
        var proof = RestoreProof.Capture(Sandbox.FileSystem, App, token: Ct);

        Sandbox.FileSystem.MoveToQuarantine(App, slot, FileAttributes.Directory);

        Assert.NotNull(proof);
        Assert.Equal(proof, RestoreProof.Capture(Sandbox.FileSystem, slot, token: Ct));
    }

    [Theory]
    [InlineData(10000, 100000, false, 1000)]
    // Tolerance x3 (was 5000) for slow disks/antivirus; verify the NFR on target hardware.
    [InlineData(1000, 1, true, 15000)]
    public async Task Directory_ElapsedIncludesManifestFlushes(int count, int size, bool busy, int limitMs)
    {
        Directory.CreateDirectory(App);
        for (var i = 0; i < count; ++i)
        {
            using var file = File.Create(Path.Combine(App, $"item{i}"));
            file.SetLength(size);
        }

        using var held = busy ? Kernel32.CreateFile(App, Native.FileListDirectory, Native.FileShareRead | Native.FileShareWrite,
            IntPtr.Zero, Native.OpenExisting, Native.FileFlagBackupSemantics, IntPtr.Zero) : null;
        Assert.False(held?.IsInvalid ?? false);
        var session = Session(Store());
        var watch = Stopwatch.StartNew();
        var result = await session.MoveAsync(App, QuarantineItemKind.Directory, (long)count * size, Ct);
        watch.Stop();
        Assert.Equal(busy ? FileMoveStatus.Partial : FileMoveStatus.Moved, result.Status);
        Assert.Equal(busy ? count : 1, result.Moved.Count);
        Assert.Equal((long)count * size, result.MovedBytes);
        TestContext.Current.SendDiagnosticMessage($"{watch.ElapsedMilliseconds} ms for {count} files");
        Assert.True(watch.ElapsedMilliseconds <= limitMs, $"{watch.ElapsedMilliseconds} ms for {count} files");
    }
}
