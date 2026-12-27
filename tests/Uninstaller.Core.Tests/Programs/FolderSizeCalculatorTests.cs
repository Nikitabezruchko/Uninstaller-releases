using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs.Size;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Programs;

/// <summary>F-020 AC-2, AC-7, AC-8, AC-9, AC-14, AC-18, AC-19. Fake file system only (S-17).</summary>
public sealed class FolderSizeCalculatorTests
{
    private static readonly IReadOnlySet<string> NoSkips = new HashSet<string>();

    private readonly FakeSystem _system = FakeSystem.CreateDefault("u");
    private readonly RecordingFileSystem _fs;
    private readonly FolderSizeCalculator _calculator;
    private readonly PathNormalizer _normalizer;

    public FolderSizeCalculatorTests()
    {
        _fs = new RecordingFileSystem(_system.FileSystem);
        _calculator = new FolderSizeCalculator(_fs, new ListLogger<FolderSizeCalculatorTests>());
        _normalizer = new PathNormalizer(_system.Environment, _fs);
    }

    private NormalizedPath P(string path) => _normalizer.Normalize(path, PathInputKind.Literal).Value!;

    private FolderSize? Calculate(string root, IReadOnlySet<string>? skips = null) => Calculate(root, CancellationToken.None, skips);

    private FolderSize? Calculate(string root, CancellationToken ct, IReadOnlySet<string>? skips = null) =>
        _calculator.Calculate(P(root), skips ?? NoSkips, ct);

    [Fact]
    public void SumsFilesOfTheFolderAndSubfolders_Exactly() // AC-2
    {
        _system.FileSystem.AddSizedFile(@"C:\Apps\Foo\a.bin", 100).AddSizedFile(@"C:\Apps\Foo\b.bin", 200).AddSizedFile(@"C:\Apps\Foo\sub\c.bin", 300);

        Assert.Equal(new FolderSize(600, false), Calculate(@"C:\Apps\Foo"));
    }

    [Fact]
    public void LinksAreNotFollowedNorCounted() // AC-7
    {
        _system.FileSystem
            .AddSizedFile(@"C:\Apps\Foo\a.bin", 10)
            .AddSizedFile(@"C:\Big\huge.bin", 1L << 30)
            .AddJunction(@"C:\Apps\Foo\link", @"C:\Windows")
            .AddSymbolicLink(@"C:\Apps\Foo\huge-link.bin", @"C:\Big\huge.bin", isDirectory: false);

        Assert.Equal(new FolderSize(10, false), Calculate(@"C:\Apps\Foo"));
        Assert.DoesNotContain(_fs.Calls, c => c.Path.StartsWith(@"C:\Windows", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(_fs.PathsOf("EnumerateDirectory"), p => p.EndsWith("link", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void OtherProgramsRoots_AreSkippedWhole() // AC-8
    {
        _system.FileSystem.AddSizedFile(@"C:\Steam\steam.dll", 10 << 20).AddSizedFile(@"C:\Steam\steamapps\common\Game\g.pak", 5L << 30);
        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\Steam\steamapps\common\Game" };

        Assert.Equal(new FolderSize(10 << 20, false), Calculate(@"C:\Steam", skip));
        Assert.DoesNotContain(_fs.PathsOf("EnumerateDirectory"), p => p.StartsWith(@"C:\Steam\steamapps\common\Game", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void UnreadableSubfolder_GivesApproximateSumOfTheRest() // AC-9
    {
        _system.FileSystem.AddSizedFile(@"C:\Apps\Foo\a.bin", 100).AddSizedFile(@"C:\Apps\Foo\locked\x.bin", 999).AddSizedFile(@"C:\Apps\Foo\ok\y.bin", 50);
        _system.FileSystem.InjectFault(FakeFileSystemOperation.EnumerateDirectory, @"C:\Apps\Foo\locked", IoErrorKind.AccessDenied);

        Assert.Equal(new FolderSize(150, true), Calculate(@"C:\Apps\Foo"));
    }

    [Fact]
    public void MissingOrUnreadableRoot_IsNull()
    {
        _system.FileSystem.AddDirectory(@"C:\Apps\Locked");
        _system.FileSystem.InjectFault(FakeFileSystemOperation.EnumerateDirectory, @"C:\Apps\Locked", IoErrorKind.AccessDenied);

        Assert.Null(Calculate(@"C:\Apps\Nope"));
        Assert.Null(Calculate(@"C:\Apps\Locked"));
    }

    [Fact]
    public void Cancellation_StopsBeforeTheNextFolder() // AC-14
    {
        for (var i = 0; i < 50; i++)
        {
            _system.FileSystem.AddSizedFile($@"C:\Apps\Big\d{i}\f.bin", 1);
        }

        using var cts = new CancellationTokenSource();
        _fs.OnEnumerate = _ => cts.Cancel(); // the "slow disk" is cancelled during the first listing

        Assert.ThrowsAny<OperationCanceledException>(() => Calculate(@"C:\Apps\Big", cts.Token));
        Assert.Single(_fs.PathsOf("EnumerateDirectory"));
    }

    [Fact]
    public void OnlyListingIsUsed_NothingIsChanged() // AC-18, FR-11
    {
        _system.FileSystem.AddSizedFile(@"C:\Apps\Foo\a.bin", 1).AddSizedFile(@"C:\Apps\Foo\s\b.bin", 1);

        Calculate(@"C:\Apps\Foo");

        Assert.All(_fs.Calls, c => Assert.Equal("EnumerateDirectory", c.Operation));
        Assert.True(_system.Mutations.IsEmpty);
        Assert.Empty(_system.Mutations.Removals);
    }
}
