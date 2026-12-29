using System.Collections.Immutable;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Scanning;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Removal.RemovalFixture;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>BUG-049-02: inside an element-wise folder a subfolder that loses everything goes to quarantine as one move.</summary>
public sealed class WholeSubfolderTests
{
    private const string Keep = App + @"\keep.txt";
    private const string Sub = App + @"\sub";

    private readonly RemovalFixture _f = new();
    private readonly List<string> _moves = [];

    private void Add(params string[] relative)
    {
        foreach (var path in relative)
        {
            _f.Fs.AddFile(App + @"\" + path, "abc");
        }
    }

    /// <summary>The plan of the search: everything now inside <see cref="App"/> but the excluded, children before their folder.</summary>
    private Finding Folder(params string[] excluded)
    {
        var included = new List<FindingTarget>();
        var left = new List<ExcludedElement>();
        void Walk(string folder)
        {
            foreach (var child in _f.Fs.ListQuarantineSource(folder))
            {
                var target = _f.File(child.Path, child.IsDirectory).Target;
                if (excluded.Any(e => child.Path.Equals(App + @"\" + e, StringComparison.OrdinalIgnoreCase)))
                {
                    left.Add(new ExcludedElement(target, ExclusionReason.SafetyRule, "S-10", []));
                    continue;
                }

                if (child is { IsDirectory: true, IsReparsePoint: false })
                {
                    Walk(child.Path);
                }

                included.Add(target);
            }
        }

        Walk(App);
        return _f.File(App, true).WithContents(ContentPlan.Create(ContentMode.ElementWise, [.. left], [], true).WithIncluded([.. included]));
    }

    private async Task<RemovalSummary> Run(Finding finding, Action<FakeFileSystemOperation, string>? on = null,
        CancellationToken token = default, IProgress<RemovalProgress>? progress = null, params Finding[] more)
    {
        _f.Fs.OnOperation = (operation, path) =>
        {
            if (operation == FakeFileSystemOperation.Move)
            {
                _moves.Add(path);
            }

            on?.Invoke(operation, path);
        };
        return await _f.Executor().ExecuteAsync(new(_f.Targets, [finding, .. more]), _f.Index, progress, token);
    }

    private bool Exists(string relative) => _f.Fs.Exists(App + @"\" + relative);

    [Fact]
    public async Task CleanSubfolder_GoesAsOneMove_AndTheNumbersCountItsElements()
    {
        Add("keep.txt", "top.txt", @"sub\a", @"sub\b", @"sub\deep\c");
        var reports = new List<RemovalProgress>();

        var finding = Folder("keep.txt");

        var result = await Run(finding, (operation, _) =>
        {
            if (operation == FakeFileSystemOperation.Move)
            {
                Thread.Sleep(60); // past the 50 ms throttle of the progress
            }
        }, Ct, new Reports(reports));
        var last = reports.Last(r => r.ItemsTotal > 0);
        Assert.Equal((6, 6), (last.ItemsDone, last.ItemsTotal));

        var item = Assert.Single(result.Items);
        Assert.Equal(RemovalStatus.Quarantined, item.Status);
        Assert.Equal((6, 12L), (item.Moved, item.MovedBytes)); // top, sub, a, b, deep, c
        Assert.Equal([App + @"\top.txt", Sub], _moves.Order(StringComparer.OrdinalIgnoreCase).Reverse());
        Assert.True(Exists("keep.txt"));
        Assert.False(Exists("sub"));
        var items = (await _f.World.CreateStore().EnumerateAsync(Ct)).SelectMany(r => r.Parts).SelectMany(p => p.Items).ToList();
        Assert.Equal(2, items.Count);
        Assert.Equal(9, items.Single(i => i.Source == Sub).SizeBytes);
    }

    [Theory]
    [InlineData(@"sub\deep\kept")]
    [InlineData(@"sub\deep")]
    public async Task ExcludedElementInside_TheFoldersAboveItStay_TheOthersGoWhole(string excluded)
    {
        Add(@"sub\a", @"sub\deep\kept", @"sub\deep\c", @"sub\clean\d");

        var result = await Run(Folder(excluded), token: Ct);

        Assert.Equal(RemovalStatus.Quarantined, result.Items[0].Status);
        Assert.Contains(Sub + @"\clean", _moves);
        Assert.DoesNotContain(Sub, _moves);
        Assert.True(Exists(excluded));
        Assert.False(Exists(@"sub\a"));
    }

    [Fact]
    public async Task ElementThatAppearedAfterTheSearch_Stays()
    {
        Add(@"sub\a", @"sub\deep\c", @"sub\clean\d");
        var finding = Folder();
        Add(@"sub\deep\new");

        await Run(finding, token: Ct);

        Assert.True(Exists(@"sub\deep\new"));
        Assert.False(Exists(@"sub\deep\c"));
        Assert.Contains(Sub + @"\clean", _moves);
        Assert.DoesNotContain(Sub, _moves);
    }

    [Fact]
    public async Task ElementThatAppearsBetweenTheCheckAndTheMove_Stays()
    {
        Add(@"sub\a", @"sub\deep\c");
        var added = false;

        // The second listing of the folder is the comparison right before the move: the object appears before it compares.
        var listed = 0;
        await Run(Folder(), (operation, path) =>
        {
            if (!added && operation == FakeFileSystemOperation.ListQuarantineSource && path.Equals(Sub, StringComparison.OrdinalIgnoreCase)
                && ++listed == 2)
            {
                added = true;
                Add(@"sub\late");
            }
        }, Ct);

        Assert.True(added);
        Assert.True(Exists(@"sub\late"));
        Assert.False(Exists(@"sub\a"));
        Assert.False(Exists(@"sub\deep"));
    }

    [Fact]
    public async Task ASeparateFindingInside_IsRemovedByItself()
    {
        Add(@"sub\a", @"sub\own", @"sub\clean\d");
        var finding = Folder();

        var result = await Run(finding, token: Ct, more: _f.File(Sub + @"\own"));

        // As element by element: the folder comes first in the plan and takes the element, the finding's own turn finds it gone.
        Assert.Equal([RemovalStatus.Quarantined, RemovalStatus.AlreadyAbsent], result.Items.Select(i => i.Status));
        Assert.Contains(Sub + @"\a", _moves); // "sub" did not go whole
        Assert.Contains(Sub + @"\own", _moves);
        Assert.Contains(Sub + @"\clean", _moves);
    }

    [Fact]
    public async Task ABusyFileDeepInside_OnlyItStays_AndItsSiblingsStillGoWhole()
    {
        Add(@"sub\x\y\busy", @"sub\x\y\f", @"sub\x\z\g", @"sub\w\h");
        _f.Fs.MarkBusy(App + @"\sub\x\y\busy");

        var reports = new List<RemovalProgress>();

        var result = await Run(Folder(), (operation, _) =>
        {
            if (operation == FakeFileSystemOperation.Move)
            {
                Thread.Sleep(60);
            }
        }, Ct, new Reports(reports));
        var done = reports.Where(r => r.ItemsTotal > 0).Select(r => r.ItemsDone).ToList();
        Assert.Equal(done.Order(), done);

        Assert.Equal((RemovalStatus.Failed, "Partial"), (result.Items[0].Status, result.Items[0].ReasonCode));
        Assert.True(Exists(@"sub\x\y\busy"));
        Assert.False(Exists(@"sub\x\y\f"));
        Assert.False(Exists(@"sub\x\z"));
        Assert.False(Exists(@"sub\w"));
        Assert.Contains(Sub + @"\w", _moves);
    }

    [Theory]
    [InlineData(1, "walk")]
    [InlineData(2, "revalidation")]
    public async Task StopWhileASubfolderIsChecked_WhatWentBeforeStaysRecorded(int listing, string stage)
    {
        _ = stage;
        Add("a-first", @"sub\b", @"sub\c");
        using var cancel = new CancellationTokenSource();
        var listed = 0;

        var result = await Run(Folder(), (operation, path) =>
        {
            if (operation == FakeFileSystemOperation.ListQuarantineSource && path.Equals(Sub, StringComparison.OrdinalIgnoreCase)
                && ++listed == listing)
            {
                cancel.Cancel();
            }
        }, cancel.Token);

        var item = Assert.Single(result.Items);
        Assert.Equal((RemovalStatus.Failed, "StoppedPartly", 1), (item.Status, item.ReasonCode, item.Moved));
        Assert.Equal(3, item.Remaining);
        Assert.True(result.Cancelled);
        Assert.True(Exists(@"sub\b"));
        Assert.True(Exists(@"sub\c"));
    }

    [Fact]
    public async Task FoldersOverTheLimit_AreSplit_AFlatOneGoesElementByElement()
    {
        for (var i = 0; i < 2001; i++)
        {
            Add(@"flat\f" + i);
        }

        for (var i = 0; i < 1001; i++)
        {
            Add(@"tree\one\f" + i, @"tree\two\f" + i);
        }

        var result = await Run(Folder(), token: Ct);

        Assert.Equal(RemovalStatus.Quarantined, result.Items[0].Status);
        Assert.Equal(4008, result.Items[0].Moved); // 4003 files; flat, tree, one, two; the emptied folder itself
        Assert.Contains(App + @"\tree\one", _moves);
        Assert.Contains(App + @"\tree\two", _moves);
        Assert.Contains(App + @"\flat\f0", _moves);
        Assert.DoesNotContain(App + @"\tree\one\f0", _moves);
        Assert.Equal(2001 + 5, _moves.Count); // flat: its files, then itself empty; tree: one, two, itself; the folder of the finding
    }

    [Theory] // S-10, S3-1: after the folder's list is read - during the comparison, or at the very move
    [InlineData(true)]
    [InlineData(false)]
    public async Task ElementThatAppearsDuringTheComparisonOrTheMove_StaysWhereItAppeared(bool atTheMove)
    {
        Add(@"sub\a", @"sub\deep\c");
        var listed = 0;
        var added = false;

        var result = await Run(Folder(), (operation, path) =>
        {
            var now = atTheMove
                ? operation == FakeFileSystemOperation.Move && path.Equals(Sub, StringComparison.OrdinalIgnoreCase)
                : operation == FakeFileSystemOperation.ListQuarantineSource && path.Equals(Sub + @"\deep", StringComparison.OrdinalIgnoreCase)
                    && ++listed == 2;
            if (now && !added)
            {
                added = true;
                Add(@"sub\late");
            }
        }, Ct);

        Assert.True(added);
        Assert.True(Exists(@"sub\late"));
        Assert.False(Exists(@"sub\a"));
        Assert.False(Exists(@"sub\deep"));
        Assert.Equal(RemovalStatus.Quarantined, result.Items[0].Status);
        var items = (await _f.World.CreateStore().EnumerateAsync(Ct)).SelectMany(r => r.Parts).SelectMany(p => p.Items);
        Assert.DoesNotContain(items, i => i.State == QuarantineItemState.InQuarantine && i.Source == Sub);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheFolderCannotBeReturned_ItStaysInQuarantine_AndTheResultSaysSo(bool quarantineOff)
    {
        Add(@"sub\a");
        var finding = Folder();
        ImmutableArray<Finding> selected = [finding];
        var identities = PermanentDeleteGate.CaptureIdentities(selected, _f.Fs);
        var plan = quarantineOff
            ? new RemovalPlan(_f.Targets, selected, QuarantineMode.PermanentByUserChoice)
            {
                Consent = PermanentDeleteGate.TryConsent(selected, PermanentDeleteGate.Assess(selected, true), identities),
            }
            : new RemovalPlan(_f.Targets, selected);
        var moves = 0;
        _f.Fs.OnOperation = (operation, path) =>
        {
            if (operation != FakeFileSystemOperation.Move || !(path.Equals(Sub, StringComparison.OrdinalIgnoreCase) || moves > 0))
            {
                return;
            }

            if (++moves == 1)
            {
                Add(@"sub\late");
                identities[Sub + @"\late"] = _f.Fs.GetQuarantineSourceIdentity(Sub + @"\late")!; // even a consented one is kept
            }
            else if (moves == 2)
            {
                _f.Fs.AddDirectory(Sub); // the place is taken: nothing is replaced
            }
        };

        var result = await _f.Executor().ExecuteAsync(plan, _f.Index, cancellationToken: Ct);

        Assert.True(moves >= 2);
        Assert.Equal((RemovalStatus.Failed, RemovalItemResult.ChangedDuringMove), (result.Items[0].Status, result.Items[0].ReasonCode));
        var items = (await _f.World.CreateStore().EnumerateAsync(Ct)).SelectMany(r => r.Parts).SelectMany(p => p.Items);
        Assert.Contains(items, i => i.State == QuarantineItemState.InQuarantine && i.Source == Sub);
    }

    [Fact]
    public async Task SharedCounterThatGrowsAfterTheCheck_TheFileStays()
    {
        Add(@"sub\a.dll", @"sub\deep\c");
        var listed = 0;

        await Run(Folder(), (operation, path) =>
        {
            if (operation == FakeFileSystemOperation.ListQuarantineSource && path.Equals(Sub, StringComparison.OrdinalIgnoreCase)
                && ++listed == 2)
            {
                _f.Registry.AddValue(RegistryHive.LocalMachine, View, SharedFileData.SharedDllsKey, Sub + @"\a.dll", RegistryValue.DWord(2));
            }
        }, Ct);

        Assert.True(Exists(@"sub\a.dll"));
        Assert.False(Exists(@"sub\deep"));
    }

    [Fact]
    public async Task ALinkInsideAWholeSubfolder_GoesAsTheLink_ItsTargetIsNotTouched()
    {
        Add(@"sub\a");
        _f.Fs.AddFile(@"C:\Elsewhere\keep", "k").AddJunction(Sub + @"\link", @"C:\Elsewhere");

        var result = await Run(Folder(), token: Ct);

        Assert.Equal(RemovalStatus.Quarantined, result.Items[0].Status);
        Assert.Contains(Sub, _moves);
        Assert.DoesNotContain(_moves, m => m.StartsWith(@"C:\Elsewhere", StringComparison.OrdinalIgnoreCase));
        Assert.True(_f.Fs.Exists(@"C:\Elsewhere\keep"));
    }

    [Fact] // R3-1
    public async Task AVanishedElement_DoesNotMakeTheChecksGrowWithTheDepth()
    {
        const string deep = @"sub\1\2\3\4\5\6\7\8";
        Add(deep + @"\f", deep + @"\gone", @"sub\clean\d");
        var finding = Folder();
        _f.Fs.RemoveByAnotherProcess(App + @"\" + deep + @"\gone");
        var reads = 0;

        await Run(finding, (operation, path) =>
        {
            if (operation == FakeFileSystemOperation.GetQuarantineSourceIdentity
                && path.Equals(App + @"\" + deep + @"\f", StringComparison.OrdinalIgnoreCase))
            {
                reads++;
            }
        }, Ct);

        Assert.InRange(reads, 1, 8); // once in the walk which finds it out, once on its own
        Assert.Contains(Sub + @"\clean", _moves);
        Assert.False(Exists("sub"));
    }

    [Fact]
    public async Task RestoreAfterAWholeSubfolderMove_BringsEverythingBack()
    {
        Add("keep.txt", @"sub\a", @"sub\deep\c");
        await Run(Folder("keep.txt"), token: Ct);
        var store = _f.World.CreateStore();
        var operation = (await store.EnumerateAsync(Ct)).Single().OperationId;

        using var restore = new RestoreExecutor(store, [new FileRemovalHandler()], _f.World.Journal,
            (targets, _) => Task.FromResult<ForeignInstallIndex?>(new(targets, 1, [], PathTrie.Build([]), [])));
        var restored = await restore.RestoreAsync(new(operation), cancellationToken: Ct);

        Assert.Equal(RestoreStatus.Restored, Assert.Single(restored.Items).Outcome.Status);
        Assert.True(Exists(@"sub\a"));
        Assert.True(Exists(@"sub\deep\c"));
    }

    [Fact]
    public async Task SharedFileDeepInside_Stays_AsElementByElement()
    {
        Add(@"sub\deep\shared.dll", @"sub\deep\c", @"sub\clean\d");
        _f.Registry.AddValue(RegistryHive.LocalMachine, View, SharedFileData.SharedDllsKey, Sub + @"\deep\shared.dll", RegistryValue.DWord(2));

        var result = await Run(Folder(), token: Ct);

        Assert.Equal("Partial", result.Items[0].ReasonCode);
        Assert.True(Exists(@"sub\deep\shared.dll"));
        Assert.False(Exists(@"sub\deep\c"));
        Assert.Contains(Sub + @"\clean", _moves);
        Assert.DoesNotContain(Sub + @"\deep\shared.dll", _moves);
    }

    [Fact]
    public async Task QuarantineOff_AnObjectTheConsentDoesNotKnow_DoesNotKeepItsNeighboursFromBeingErased()
    {
        Add(@"sub\a", @"sub\b", @"sub\clean\d");
        var finding = Folder();
        ImmutableArray<Finding> selected = [finding];
        var identities = PermanentDeleteGate.CaptureIdentities(selected, _f.Fs);
        identities.Remove(Sub + @"\b");
        var consent = PermanentDeleteGate.TryConsent(selected, PermanentDeleteGate.Assess(selected, true), identities)!;

        var result = await _f.Executor().ExecuteAsync(new(_f.Targets, selected, QuarantineMode.PermanentByUserChoice) { Consent = consent },
            _f.Index, cancellationToken: Ct);

        var items = (await _f.World.CreateStore().EnumerateAsync(Ct)).SelectMany(r => r.Parts).SelectMany(p => p.Items)
            .Where(i => i.State == QuarantineItemState.InQuarantine).ToList();
        Assert.Equal(Sub + @"\b", Assert.Single(items).Source);
        Assert.Equal(1, result.KeptInQuarantine);
    }

    [Fact]
    public async Task StopWhileAWholeFolderIsLookedAtBeforeItsMove_NothingIsMoved()
    {
        Add(@"sub\a", "b");
        using var cancel = new CancellationTokenSource();
        var listed = 0;

        var result = await Run(RemovalFixture.Whole(_f.File(App, true)), (operation, path) =>
        {
            if (operation == FakeFileSystemOperation.ListQuarantineSource && path.Equals(App, StringComparison.OrdinalIgnoreCase))
            {
                listed++;
                cancel.Cancel();
            }
        }, cancel.Token);

        Assert.True(listed > 0);
        Assert.Equal((RemovalStatus.NotExecuted, "Cancelled"), (result.Items[0].Status, result.Items[0].ReasonCode));
        Assert.True(result.Cancelled);
        Assert.True(Exists(@"sub\a"));
        Assert.True(Exists("b"));
    }

    private sealed class Reports(List<RemovalProgress> values) : IProgress<RemovalProgress>
    {
        public void Report(RemovalProgress value) => values.Add(value);
    }
}
