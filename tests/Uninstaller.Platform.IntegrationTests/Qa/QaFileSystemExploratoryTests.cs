using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.IntegrationTests.Sandbox;

namespace Uninstaller.Platform.IntegrationTests.Qa;

/// <summary>
/// P-01 QA (F-003): exploratory checks of the real file system beyond the contract set — reserved device names, Unicode,
/// length limits, concurrent removal during enumeration, hard links, readers during atomic replace / append, NFR-2.
/// Everything happens inside the S-17 sandbox.
/// </summary>
public sealed class QaFileSystemExploratoryTests : SandboxTestBase
{
    private IFileSystem Fs => Sandbox.FileSystem;

    private string P(string relative) => Path.Combine(Sandbox.Directory, relative);

    /// <summary>FR-20: paths are literal — DOS device names are ordinary entries under "\\?\", never the devices.</summary>
    [Theory]
    [InlineData("CON")]
    [InlineData("NUL.txt")]
    [InlineData("com1")]
    [InlineData("AUX.tar.gz")]
    [InlineData("LPT9")]
    [InlineData("CONIN$")]
    public void ReservedDeviceNames_AreLiteralEntries_FullLifecycle(string name)
    {
        var file = P(name);
        var dir = P(name + "_dir");
        var nestedDir = Path.Combine(dir, name);

        Fs.WriteAllBytesAtomic(file, new byte[] { 1, 2, 3 });
        Fs.AppendLine(file, "x");
        Fs.CreateDirectory(nestedDir);

        Assert.True(Fs.Exists(file));
        Assert.True(Fs.Exists(nestedDir));
        Assert.Equal([1, 2, 3, (byte)'x', (byte)'\n'], Fs.ReadAllBytes(file));
        var entry = Fs.GetEntry(file);
        Assert.NotNull(entry);
        Assert.Equal(name, entry.Name);
        Assert.Equal(file, entry.Path);
        Assert.Contains(Fs.EnumerateDirectory(Sandbox.Directory), e => e.Name == name && !e.IsDirectory);

        Fs.Move(file, P(name + ".moved"));
        Fs.DeleteFile(P(name + ".moved"));
        Fs.DeleteEmptyDirectory(nestedDir);

        Assert.False(Fs.Exists(file));
        Assert.False(Fs.Exists(nestedDir));
        Assert.Empty(Fs.EnumerateDirectory(dir));
    }

    /// <summary>US-1 / FR-3: non-ASCII names (BMP and surrogate pairs) round-trip exactly; lookups are case-insensitive
    /// by the volume's upcase table; the stored spelling is what is returned.</summary>
    [Theory]
    [InlineData("Ünïcødé файл", "üNÏCØDÉ ФАЙЛ")]
    [InlineData("日本語のフォルダ", "日本語のフォルダ")]
    [InlineData("emoji 😀🎉", "EMOJI 😀🎉")]
    [InlineData("Ωmega Σ", "ωMEGA σ")]
    public void UnicodeNames_RoundTrip_StoredSpellingReturned(string name, string otherCase)
    {
        var dir = P(name);
        var file = Path.Combine(dir, name + ".bin");

        Fs.CreateDirectory(dir);
        Fs.WriteAllBytesAtomic(file, new byte[] { 42 });

        Assert.True(Fs.Exists(P(otherCase)));
        var described = Fs.GetEntry(P(otherCase));
        Assert.NotNull(described);
        Assert.Equal(name, described.Name);
        Assert.Equal([42], Fs.ReadAllBytes(Path.Combine(P(otherCase), name + ".bin")));
        var all = Fs.EnumerateRecursive(Sandbox.Directory).ToList();
        Assert.Contains(all, e => e.Path == dir && e.IsDirectory);
        Assert.Contains(all, e => e.Path == file && e.Name == name + ".bin");
        Assert.Equal(file, Fs.TryGetLongPath(file));

        Fs.DeleteFile(file);
        Fs.DeleteEmptyDirectory(dir);
        Assert.False(Fs.Exists(dir));
    }

    /// <summary>FR-20: a 255-character segment works; 256 is InvalidPath before the OS, in queries and mutations alike,
    /// and nothing is created.</summary>
    [Fact]
    public void SegmentLength_255Works_256InvalidPathEverywhere_NothingCreated()
    {
        var ok = P(new string('a', 255));
        var tooLong = P(new string('b', 256));

        Fs.CreateDirectory(ok);
        Assert.True(Fs.Exists(ok));

        Assert.Equal(IoErrorKind.InvalidPath, Assert.Throws<SystemIoException>(() => Fs.Exists(tooLong)).Kind);
        Assert.Equal(IoErrorKind.InvalidPath, Assert.Throws<SystemIoException>(() => Fs.GetEntry(tooLong)).Kind);
        Assert.Equal(IoErrorKind.InvalidPath, Assert.Throws<SystemIoException>(() => Fs.CreateDirectory(tooLong)).Kind);
        Assert.Equal(IoErrorKind.InvalidPath, Assert.Throws<SystemIoException>(() => Fs.WriteAllBytesAtomic(tooLong, new byte[] { 1 })).Kind);
        Assert.Equal(IoErrorKind.InvalidPath, Assert.Throws<SystemIoException>(() => Fs.Move(ok, tooLong)).Kind);
        Assert.Single(Fs.EnumerateDirectory(Sandbox.Directory));
    }

    /// <summary>
    /// FR-3 / FR-14: a path of the maximum length the contract accepts (32 767 characters, as the fake) must behave the same in
    /// queries and mutations. Creating it succeeds (handle-relative opens), so the queries must see it too — otherwise the
    /// product can create entries that it can neither find nor clean up by path.
    /// </summary>
    [Fact]
    [Trait("Bug", "BUG-003-01")]
    public void MaxLengthPath_CreatedByContract_IsVisibleToQueries()
    {
        var path = BuildPathOfLength(LiteralMax);
        Assert.Equal(LiteralMax, path.Length);

        Fs.CreateDirectory(path);

        Assert.True(Fs.Exists(path));
        Assert.NotNull(Fs.GetEntry(path));
        Assert.Empty(Fs.EnumerateDirectory(path));
    }

    /// <summary>Same limit for a file: atomic write (its ".tmp" is 4 characters longer — over the limit) and the read-back.</summary>
    [Fact]
    [Trait("Bug", "BUG-003-01")]
    public void MaxLengthPath_FileQueriesAndAtomicWriteAgreeWithFake()
    {
        // The fake: WriteAllBytesAtomic of a path whose "<path>.tmp" exceeds 32 767 -> InvalidPath; at 32 763 it works.
        var path = BuildPathOfLength(LiteralMax - 4);
        Fs.CreateDirectory(path[..path.LastIndexOf('\\')]);

        Fs.WriteAllBytesAtomic(path, new byte[] { 5 });

        Assert.True(Fs.Exists(path));
        Assert.Equal([5], Fs.ReadAllBytes(path));
    }

    /// <summary>Edge case of the spec: a folder removed by another process during the recursive enumeration — an element
    /// with ContentError = NotFound, the enumeration continues.</summary>
    [Fact]
    public void EnumerateRecursive_FolderRemovedMeanwhile_NotFoundElement_EnumerationContinues()
    {
        Directory.CreateDirectory(P(@"a"));
        File.WriteAllBytes(P(@"a\a1.txt"), [1]);
        Directory.CreateDirectory(P(@"m\gone"));
        Directory.CreateDirectory(P(@"z"));
        File.WriteAllBytes(P(@"z\z1.txt"), [1]);

        var seen = new List<FileSystemEntry>();
        foreach (var entry in Fs.EnumerateRecursive(Sandbox.Directory))
        {
            seen.Add(entry);
            if (entry.Name == "a1.txt")
            {
                // "another process": m\gone is listed in m's children only after m is opened; remove m entirely now.
                Directory.Delete(QaRaw.Extended(P("m")), recursive: true);
            }
        }

        var m = Assert.Single(seen, e => e.Path == P("m"));
        Assert.Equal(IoErrorKind.NotFound, m.ContentError);
        Assert.Contains(seen, e => e.Path == P(@"z\z1.txt"));
    }

    /// <summary>Disposing the enumerator in the middle releases every directory handle: the tree can be removed at once.</summary>
    [Fact]
    public void EnumerateRecursive_DisposedEarly_ReleasesHandles()
    {
        var deep = P(@"d1\d2\d3\d4");
        Directory.CreateDirectory(deep);
        File.WriteAllBytes(Path.Combine(deep, "f.txt"), [1]);

        using (var enumerator = Fs.EnumerateRecursive(Sandbox.Directory).GetEnumerator())
        {
            while (enumerator.MoveNext() && enumerator.Current.Name != "f.txt")
            {
            }
        }

        Fs.DeleteFile(Path.Combine(deep, "f.txt"));
        foreach (var dir in new[] { deep, P(@"d1\d2\d3"), P(@"d1\d2"), P("d1") })
        {
            Fs.DeleteEmptyDirectory(dir);
        }

        Assert.Empty(Fs.EnumerateDirectory(Sandbox.Directory));
    }

    /// <summary>Hard links: deleting one name removes only that name; the other name and its content stay.</summary>
    [Fact]
    public void DeleteFile_HardLink_OnlyThatNameRemoved()
    {
        File.WriteAllBytes(P("original.txt"), [9, 9]);
        QaRaw.CreateHardLink(P("hard.txt"), P("original.txt"));

        Fs.DeleteFile(P("hard.txt"));

        Assert.False(Fs.Exists(P("hard.txt")));
        Assert.Equal([9, 9], Fs.ReadAllBytes(P("original.txt")));
    }

    /// <summary>FR-8: a reader that keeps the file open (sharing read/write/delete) does not block the atomic replace or the
    /// append; the reader keeps seeing the old data, a new reader sees the new.</summary>
    [Fact]
    public void AtomicReplaceAndAppend_WithOpenReader_Succeed()
    {
        var path = P("journal.json");
        File.WriteAllBytes(path, [1]);
        using (var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            Fs.WriteAllBytesAtomic(path, new byte[] { 2, 2 });
            Assert.Equal(1, reader.ReadByte());
        }

        Assert.Equal([2, 2], Fs.ReadAllBytes(path));

        using (var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            Fs.AppendLine(path, "line");
            Assert.Equal(2, reader.ReadByte());
        }

        Assert.Equal([2, 2, (byte)'l', (byte)'i', (byte)'n', (byte)'e', (byte)'\n'], Fs.ReadAllBytes(path));
    }

    /// <summary>AppendLine writes UTF-8 (non-ASCII and surrogate pairs) without a BOM.</summary>
    [Fact]
    public void AppendLine_Utf8WithoutBom()
    {
        var path = P("log.txt");

        Fs.AppendLine(path, "Привет 😀");
        Fs.AppendLine(path, string.Empty);

        Assert.Equal(System.Text.Encoding.UTF8.GetBytes("Привет 😀\n\n"), Fs.ReadAllBytes(path));
    }

    /// <summary>Large content: 32 MB through the atomic write and the read (buffer growth path).</summary>
    [Fact]
    public void LargeFile_AtomicWriteAndRead_RoundTrip()
    {
        var data = new byte[32 * 1024 * 1024];
        new Random(7).NextBytes(data);
        var path = P("big.bin");

        Fs.WriteAllBytesAtomic(path, data);

        Assert.True(data.AsSpan().SequenceEqual(Fs.ReadAllBytes(path)));
        Assert.Equal(data.Length, Fs.GetEntry(path)!.Length);
    }

    /// <summary>Empty content and an empty file.</summary>
    [Fact]
    public void EmptyFile_AtomicWriteAndRead()
    {
        var path = P("empty.bin");
        File.WriteAllBytes(path, [1, 2, 3]);

        Fs.WriteAllBytesAtomic(path, ReadOnlyMemory<byte>.Empty);

        Assert.Empty(Fs.ReadAllBytes(path));
        Assert.Equal(0, Fs.GetEntry(path)!.Length);
    }

    private const int LiteralMax = 32_767;

    private string BuildPathOfLength(int length)
    {
        var path = Sandbox.Directory;
        while (path.Length < length)
        {
            var remaining = length - path.Length - 1;
            if (remaining <= 0)
            {
                break;
            }

            var segment = remaining > 255 ? (remaining - 255 < 2 ? 200 : 255) : remaining;
            path += "\\" + new string('s', segment);
        }

        return path;
    }
}
