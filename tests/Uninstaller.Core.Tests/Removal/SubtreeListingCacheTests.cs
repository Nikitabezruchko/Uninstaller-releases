using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Safety;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Removal.RemovalFixture;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>P-108, S-14: the folder lists are read once per subfolder which goes whole; nothing else is reused.</summary>
public sealed class SubtreeListingCacheTests
{
    private const string Roaming = @"C:\Users\u\AppData\Roaming";
    private const string Sub = App + @"\sub";
    private const string Last = Sub + @"\deep\c"; // judged after every list above it is already read

    private readonly RemovalFixture _f = new();
    private readonly List<string> _moves = [];

    private static void Add(RemovalFixture f, params string[] relative)
    {
        foreach (var path in relative)
        {
            f.Fs.AddFile(App + @"\" + path, "abc");
        }
    }

    private void Add(params string[] relative) => Add(_f, relative);

    private static Finding Folder(RemovalFixture f)
    {
        var included = new List<FindingTarget>();
        void Walk(string folder)
        {
            foreach (var child in f.Fs.ListQuarantineSource(folder))
            {
                if (child is { IsDirectory: true, IsReparsePoint: false })
                {
                    Walk(child.Path);
                }

                included.Add(f.File(child.Path, child.IsDirectory).Target);
            }
        }

        Walk(App);
        return f.File(App, true).WithContents(ContentPlan.Create(ContentMode.ElementWise, [], [], true).WithIncluded([.. included]));
    }

    private async Task<RemovalSummary> Run(Finding finding, Action<FakeFileSystemOperation, string> on)
    {
        _f.Fs.OnOperation = (operation, path) =>
        {
            if (operation == FakeFileSystemOperation.Move)
            {
                _moves.Add(path);
            }

            on(operation, path);
        };
        return await _f.Executor().ExecuteAsync(new(_f.Targets, [finding]), _f.Index, cancellationToken: Ct);
    }

    private static bool Is(FakeFileSystemOperation operation, string path, FakeFileSystemOperation expected, string at) =>
        operation == expected && path.Equals(at, StringComparison.OrdinalIgnoreCase);

    [Theory]
    [InlineData(App, true, false)]
    [InlineData(App, false, false)]
    [InlineData(Roaming, true, false)]
    [InlineData(Roaming, false, false)]
    [InlineData(App, true, true)]
    [InlineData(Roaming, true, true)]
    public async Task AFolderAboveReplacedOrRenamedDuringTheChecks_NothingIsMoved(string above, bool junction, bool atTheComparison)
    {
        Add(@"sub\a", @"sub\b", @"sub\deep\c");
        var finding = Folder(_f);
        var swapped = false;
        var listed = 0;

        await Run(finding, (operation, path) =>
        {
            var now = atTheComparison
                ? Is(operation, path, FakeFileSystemOperation.ListQuarantineSource, Sub) && ++listed == 2
                : Is(operation, path, FakeFileSystemOperation.GetQuarantineSourceIdentity, Last);
            if (!now || swapped)
            {
                return;
            }

            swapped = true;
            _f.Fs.Move(above, above + "-old");
            if (junction)
            {
                _f.Fs.AddJunction(above, above + "-old"); // the very same objects stay reachable by the old paths
            }

            _moves.Clear();
        });

        Assert.True(swapped);
        // At the comparison a move may still be asked for: the file system refuses a link in the path.
        if (!atTheComparison)
        {
            Assert.Empty(_moves);
        }

        var moved = above + "-old" + Sub[above.Length..];
        Assert.True(_f.Fs.Exists(moved + @"\a"));
        Assert.True(_f.Fs.Exists(moved + @"\b"));
        Assert.True(_f.Fs.Exists(moved + @"\deep\c"));
    }

    [Theory] // the window the fresh look closes: every element is judged with the lists read before the swap
    [InlineData(App, true)]
    [InlineData(Roaming, true)]
    [InlineData(App, false)]
    [InlineData(Roaming, false)]
    public async Task AFolderAboveSwappedAfterTheElementChecks_TheFreshLookRefuses(string above, bool junction)
    {
        Add(@"sub\a", @"sub\b", @"sub\deep\c");
        var finding = Folder(_f);
        var guard = new Recording(_f.Guard, _f.File(Sub, true).Target);
        var swapped = false;
        _f.Fs.OnOperation = (operation, path) =>
        {
            if (operation == FakeFileSystemOperation.Move)
            {
                _moves.Add(path);
            }

            // The first read of the subfolder's identity is the start of the last look at it.
            if (swapped || !Is(operation, path, FakeFileSystemOperation.GetQuarantineSourceIdentity, Sub))
            {
                return;
            }

            swapped = true;
            _f.Fs.Move(above, above + "-old");
            if (junction)
            {
                _f.Fs.AddJunction(above, above + "-old");
            }

            _moves.Clear();
        };

        await _f.Executor(guard).ExecuteAsync(new(_f.Targets, [finding]), _f.Index, cancellationToken: Ct);

        Assert.True(swapped);
        Assert.Empty(_moves);
        Assert.True(_f.Fs.Exists(above + "-old" + Sub[above.Length..] + @"\deep\c"));
        if (junction)
        {
            Assert.Equal((SafetyRuleId.S13, SafetyReason.ReparsePointInPath), (guard.First!.Rule, guard.First.Reason));
        }
    }

    [Theory]
    [InlineData(@"sub\late", false)]
    [InlineData(@"sub\deep\late", false)]
    [InlineData(@"sub\" + QuarantineMarker.FileName, false)]
    [InlineData(@"sub\deep\" + QuarantineMarker.FileName, false)]
    [InlineData(QuarantineMarker.FileName, false)] // above the subfolder: only the fresh look at it sees it
    [InlineData(@"sub\A", true)]
    [InlineData(@"SUB\x", true)]
    public async Task WhatAppearsAfterTheListsWereRead_Stays(string appears, bool caseTwin)
    {
        if (caseTwin)
        {
            _f.Fs.AddCaseSensitiveDirectory(App);
            _f.Fs.AddCaseSensitiveDirectory(Sub);
        }

        Add(@"sub\a", @"sub\deep\c");
        var finding = Folder(_f);
        var added = false;

        await Run(finding, (operation, path) =>
        {
            if (!added && Is(operation, path, FakeFileSystemOperation.GetQuarantineSourceIdentity, Last))
            {
                added = true;
                Add(appears);
            }
        });

        Assert.True(added);
        Assert.True(_f.Fs.Exists(App + @"\" + appears));
        Assert.DoesNotContain(Sub, _moves);
    }

    [Fact]
    public async Task TheSameObjectsGoAndStay_AsWhenEveryElementReadsAfresh()
    {
        async Task<(List<string> Moves, List<string> Left, int Reads)> Remove(bool reuse)
        {
            var f = new RemovalFixture();
            f.Fs.AddCaseSensitiveDirectory(App + @"\twins");
            Add(f, @"clean\a", @"clean\deep\b", @"shared\x.dll", @"shared\deep\c", @"marked\d", @"marked\" + QuarantineMarker.FileName,
                @"twins\t", @"twins\T", @"busy\e", @"busy\f", @"gone\g", @"gone\h", @"new\i", "top");
            f.Fs.AddFile(@"C:\Elsewhere\keep", "k").AddJunction(App + @"\clean\link", @"C:\Elsewhere");
            f.Registry.AddValue(RegistryHive.LocalMachine, View, SharedFileData.SharedDllsKey, App + @"\shared\x.dll", RegistryValue.DWord(2));
            var finding = Folder(f);
            f.Fs.MarkBusy(App + @"\busy\e");
            f.Fs.RemoveByAnotherProcess(App + @"\gone\g");
            Add(f, @"new\late");
            var moves = new List<string>();
            var reads = 0;
            f.Fs.OnOperation = (operation, path) =>
            {
                if (operation == FakeFileSystemOperation.Move)
                {
                    moves.Add(path);
                }
                else if (Is(operation, path, FakeFileSystemOperation.EnumerateDirectory, @"C:\Users"))
                {
                    reads++;
                }
            };
            var guard = reuse ? f.Guard : new ReadsAfresh(f.Guard);

            await f.Executor(guard).ExecuteAsync(new(f.Targets, [finding]), f.Index, cancellationToken: Ct);

            f.Fs.OnOperation = null;
            var left = new List<string>();
            void Walk(string folder)
            {
                foreach (var child in f.Fs.ListQuarantineSource(folder))
                {
                    left.Add(child.Path);
                    if (child is { IsDirectory: true, IsReparsePoint: false })
                    {
                        Walk(child.Path);
                    }
                }
            }

            Walk(App);
            return (moves, left, reads);
        }

        var reused = await Remove(reuse: true);
        var fresh = await Remove(reuse: false);

        Assert.Equal(fresh.Moves, reused.Moves);
        Assert.Equal(fresh.Left, reused.Left);
        Assert.Contains(App + @"\clean", reused.Moves);
        Assert.Contains(App + @"\shared\x.dll", reused.Left);
        Assert.Contains(App + @"\marked\d", reused.Left);
        Assert.Contains(App + @"\new\late", reused.Left);
        Assert.True(reused.Reads < fresh.Reads, $"{reused.Reads} of {fresh.Reads}");
    }

    [Fact]
    public async Task ListsAboveAreReadOncePerSubfolder_AndAgainForTheNextOneAndForASingleElement()
    {
        for (var i = 0; i < 5; i++)
        {
            Add(@"one\f" + i, @"two\deep\f" + i);
        }

        Add("top");
        var reads = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var atMove = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);

        await Run(Folder(_f), (operation, path) =>
        {
            if (operation == FakeFileSystemOperation.EnumerateDirectory)
            {
                reads[path] = reads.GetValueOrDefault(path) + 1;
            }
            else if (operation == FakeFileSystemOperation.Move)
            {
                atMove[path] = new(reads, StringComparer.OrdinalIgnoreCase);
                reads.Clear();
            }
        });

        Assert.Equal([App + @"\one", App + @"\top", App + @"\two"], _moves.Where(m => m != App).Order(StringComparer.OrdinalIgnoreCase));
        foreach (var above in new[] { @"C:\", @"C:\Users", Roaming, App })
        {
            // Once for all the elements and once for the look at the subfolder itself; the first one also follows the look at the finding.
            var expected = _moves.Where(m => m != App).Select((m, i) => (m.EndsWith("top", StringComparison.Ordinal) ? 1 : 2) + (i == 0 ? 1 : 0));
            Assert.Equal(expected, _moves.Where(m => m != App).Select(m => atMove[m].GetValueOrDefault(above)));
        }

        Assert.Equal(2, atMove[App + @"\one"][App + @"\one"]); // the subfolder itself, for any number of files
        Assert.Equal(1, atMove[App + @"\two"][App + @"\two\deep"]);
    }

    [Theory] // S-14: after a check or a move of a folder did not hold, nothing inside it reuses a list
    [InlineData(false)]
    [InlineData(true)]
    public async Task InsideAFolderWhichDidNotGoWhole_EveryElementReadsAfresh_ASiblingStillReadsOnce(bool moveFails)
    {
        for (var i = 0; i < 5; i++)
        {
            Add(@"sub\deep\f" + i, @"zother\f" + i);
        }

        Add(@"sub\zz");
        var finding = Folder(_f);
        if (moveFails)
        {
            _f.Fs.MarkBusy(Sub + @"\zz"); // every check of "sub" passes, its move does not
        }
        else
        {
            _f.Fs.RemoveByAnotherProcess(Sub + @"\zz"); // "sub" is refused
        }

        var reads = 0;
        var guard = new ReadsPerRecheck(_f.Guard, () => reads);
        _f.Fs.OnOperation = (operation, path) =>
        {
            if (operation == FakeFileSystemOperation.Move)
            {
                _moves.Add(path);
            }
            else if (Is(operation, path, FakeFileSystemOperation.EnumerateDirectory, App))
            {
                reads++;
            }
        };

        await _f.Executor(guard).ExecuteAsync(new(_f.Targets, [finding]), _f.Index, cancellationToken: Ct);

        Assert.Contains(Sub + @"\deep", _moves);
        Assert.Contains(App + @"\zother", _moves);
        // The last look at each element: in "sub\deep" every one reads the list of a folder above, in the sibling only the first does.
        Assert.All(Enumerable.Range(0, 5), i => Assert.Equal(1, guard.Last(Sub + @"\deep\f" + i)));
        Assert.Equal(1, Enumerable.Range(0, 5).Sum(i => guard.Last(App + @"\zother\f" + i)));
    }

    /// <summary>The real guard; remembers how many lists were read by its latest answer about each path.</summary>
    private sealed class ReadsPerRecheck(ISafetyGuard inner, Func<int> reads) : ISafetyGuard
    {
        private readonly Dictionary<string, int> _last = new(StringComparer.OrdinalIgnoreCase);

        public int Last(string path) => _last[path];

        public SafetyVerdict Recheck(FindingTarget target, SafetyContext context)
        {
            var before = reads();
            var verdict = inner.Recheck(target, context);
            if (target is FileSystemTarget file)
            {
                _last[file.Path.Value] = reads() - before;
            }

            return verdict;
        }

        public SafetyVerdict Evaluate(FindingTarget target, SafetyContext context) => inner.Evaluate(target, context);

        public SafetyVerdict EvaluatePath(string path, PathInputKind kind, bool isDirectory, SafetyContext context) =>
            inner.EvaluatePath(path, kind, isDirectory, context);

        public SafetyVerdict EvaluateContainer(FileSystemTarget folder, SafetyContext context) => inner.EvaluateContainer(folder, context);

        public SafetyVerdict? FindSharedUse(NormalizedPath file, SafetyContext context, bool isRecheck) =>
            inner.FindSharedUse(file, context, isRecheck);

        public SafetyVerdict ValidateQuarantineFolder(string candidate) => inner.ValidateQuarantineFolder(candidate);
    }

    /// <summary>The real guard; remembers its first fresh answer about one target.</summary>
    private sealed class Recording(ISafetyGuard inner, FindingTarget watched) : ISafetyGuard
    {
        public SafetyVerdict? First { get; private set; }

        public SafetyVerdict Recheck(FindingTarget target, SafetyContext context)
        {
            var verdict = inner.Recheck(target, context);
            if (target == watched)
            {
                First ??= verdict;
            }

            return verdict;
        }

        public SafetyVerdict Evaluate(FindingTarget target, SafetyContext context) => inner.Evaluate(target, context);

        public SafetyVerdict EvaluatePath(string path, PathInputKind kind, bool isDirectory, SafetyContext context) =>
            inner.EvaluatePath(path, kind, isDirectory, context);

        public SafetyVerdict EvaluateContainer(FileSystemTarget folder, SafetyContext context) => inner.EvaluateContainer(folder, context);

        public SafetyVerdict? FindSharedUse(NormalizedPath file, SafetyContext context, bool isRecheck) =>
            inner.FindSharedUse(file, context, isRecheck);

        public SafetyVerdict ValidateQuarantineFolder(string candidate) => inner.ValidateQuarantineFolder(candidate);
    }

    /// <summary>The same guard with a context which keeps no lists.</summary>
    private sealed class ReadsAfresh(ISafetyGuard inner) : ISafetyGuard
    {
        public SafetyVerdict Recheck(FindingTarget target, SafetyContext context) =>
            inner.Recheck(target, new SafetyContext { Index = context.Index });

        public SafetyVerdict Evaluate(FindingTarget target, SafetyContext context) => inner.Evaluate(target, context);

        public SafetyVerdict EvaluatePath(string path, PathInputKind kind, bool isDirectory, SafetyContext context) =>
            inner.EvaluatePath(path, kind, isDirectory, context);

        public SafetyVerdict EvaluateContainer(FileSystemTarget folder, SafetyContext context) => inner.EvaluateContainer(folder, context);

        public SafetyVerdict? FindSharedUse(NormalizedPath file, SafetyContext context, bool isRecheck) =>
            inner.FindSharedUse(file, context, isRecheck);

        public SafetyVerdict ValidateQuarantineFolder(string candidate) => inner.ValidateQuarantineFolder(candidate);
    }
}
