using System.Text;
using Uninstaller.Core.Abstractions;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Fakes;

/// <summary>F-002 tester round 1: exploratory boundary cases of the fake file system.</summary>
public sealed class FakeFileSystemBoundaryTests
{
    [Fact]
    public void UnicodeNames_CaseInsensitive_MoveAndDeleteHitOnlyThatEntry()
    {
        var fs = new FakeFileSystem()
            .AddFile("C:\\Данные\\Программа \U0001F600\\файл.txt", "a")
            .AddFile("C:\\Данные\\Программа \U0001F601\\файл.txt", "b");

        fs.DeleteFile("C:\\ДАННЫЕ\\ПРОГРАММА \U0001F600\\ФАЙЛ.TXT");

        Assert.False(fs.Exists("C:\\Данные\\Программа \U0001F600\\файл.txt"));
        Assert.True(fs.Exists("C:\\Данные\\Программа \U0001F601\\файл.txt"));
        Assert.Equal("C:\\Данные\\Программа \U0001F600\\файл.txt", Assert.Single(fs.Log.Removals).PhysicalTarget);
    }

    [Fact]
    public void WriteAllBytesAtomic_TempNameExceedsSegmentLimit_InvalidPath_OriginalIntact()
    {
        var path = @"C:\d\" + new string('n', 252);
        var fs = new FakeFileSystem().AddFile(path, "A");

        var error = Assert.Throws<SystemIoException>(() => fs.WriteAllBytesAtomic(path, "B"u8.ToArray()));

        Assert.Equal(IoErrorKind.InvalidPath, error.Kind);
        Assert.Equal("A", Encoding.UTF8.GetString(fs.ReadAllBytes(path)));
        Assert.Single(fs.EnumerateDirectory(@"C:\d"));
    }

    [Fact]
    public void WriteAllBytesAtomic_RetryAfterReplaceFault_Succeeds_NoTempLeft_AttributesKept()
    {
        const string path = @"C:\d\settings.json";
        var fs = new FakeFileSystem().AddFile(path, "A");
        fs.SetAttributes(path, FileAttributes.Hidden);
        fs.InjectFault(FakeFileSystemOperation.AtomicReplace, path, IoErrorKind.Busy);
        Assert.Throws<SystemIoException>(() => fs.WriteAllBytesAtomic(path, "B"u8.ToArray()));

        fs.WriteAllBytesAtomic(path, "C"u8.ToArray());

        var entry = Assert.Single(fs.EnumerateDirectory(@"C:\d"));
        Assert.True(entry.Attributes.HasFlag(FileAttributes.Hidden));
        Assert.Equal("C", Encoding.UTF8.GetString(fs.ReadAllBytes(path)));
    }

    [Fact]
    public void EnumerateRecursive_JunctionToOwnAncestor_Terminates()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\a\b\f.txt").AddJunction(@"C:\a\b\loop", @"C:\a");

        var names = fs.EnumerateRecursive(@"C:\a").Take(10).Select(e => e.Name).ToList();

        Assert.Equal(["b", "f.txt", "loop"], names);
    }

    [Fact]
    public async Task EnumerateRecursive_SuspendedMidway_DoesNotBlockOtherThreads()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\a\1.txt").AddFile(@"C:\a\2.txt");
        using var walk = fs.EnumerateRecursive(@"C:\a").GetEnumerator();
        Assert.True(walk.MoveNext());

        // A caller that cancels between items simply stops: no lock may be held across a yield.
        var delete = Task.Run(() => fs.DeleteFile(@"C:\a\2.txt"), TestContext.Current.CancellationToken);
        await delete.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.False(fs.Exists(@"C:\a\2.txt"));
    }

    [Fact]
    [Trait("Bug", "BUG-002-01")]
    public void Move_Rename_OldShortNameNoLongerResolves()
    {
        var fs = new FakeFileSystem()
            .AddDirectory(@"C:\Program Files\Vendor App")
            .AddShortName(@"C:\Program Files\Vendor App", "VENDOR~1");

        fs.Move(@"C:\Program Files\Vendor App", @"C:\Program Files\Other Product");

        // NTFS drops the old 8.3 alias on rename; a stale alias would let a test delete the renamed folder through it.
        Assert.False(fs.Exists(@"C:\Program Files\VENDOR~1"));
    }
}
