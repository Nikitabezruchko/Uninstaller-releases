using Uninstaller.Core.Findings;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Removal;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Removal.RemovalFixture;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>BUG-049-01: "Stop" inside one finding that is removed element by element.</summary>
public sealed class RemovalStopTests
{
    private readonly RemovalFixture _f = new();

    private Finding Folder(int count)
    {
        var paths = Enumerable.Range(0, count).Select(i => App + @"\f" + i).ToList();
        foreach (var path in paths)
        {
            _f.Fs.AddFile(path, "abc");
        }

        var included = paths.Select(p => _f.File(p).Target).ToList();
        return _f.File(App, true).WithContents(ContentPlan.Create(ContentMode.ElementWise, [], [], true).WithIncluded([.. included]));
    }

    private async Task<RemovalSummary> StopAfterMoves(int moves, params Finding[] items)
    {
        using var cancel = new CancellationTokenSource();
        var done = 0;
        _f.Fs.OnOperation = (operation, _) =>
        {
            if (operation == FakeFileSystemOperation.Move && ++done == moves)
            {
                cancel.Cancel();
            }
        };
        return await _f.Executor().ExecuteAsync(new(_f.Targets, [.. items]), _f.Index, cancellationToken: cancel.Token);
    }

    [Fact]
    public async Task StopInsideTheLastFinding_StopsAfterTheCurrentFile_AndReportsItAsPartlyDone()
    {
        var folder = Folder(5);
        var result = await StopAfterMoves(2, folder);

        var item = Assert.Single(result.Items);
        Assert.Equal((RemovalStatus.Failed, "StoppedPartly"), (item.Status, item.ReasonCode));
        Assert.Equal((2, 3, 6L), (item.Moved, item.Remaining, item.MovedBytes));
        Assert.True(result.Cancelled);
        Assert.Equal(3, Enumerable.Range(0, 5).Count(i => _f.Fs.Exists(App + @"\f" + i)));
        Assert.True(_f.Fs.Exists(App));
        var records = await _f.World.CreateStore().EnumerateAsync(Ct);
        Assert.Equal(2, records.SelectMany(r => r.Parts).SelectMany(p => p.Items)
            .Count(i => i.State == Core.Quarantine.QuarantineItemState.InQuarantine));
        Assert.Equal(2, records.SelectMany(r => r.Parts).SelectMany(p => p.Items).Count());
        Assert.Equal(JournalActionKind.RemovalFinished, _f.World.Journal.Entries[^1].Kind);
        Assert.NotEqual(JournalResult.Ok, _f.World.Journal.Entries[^1].Result);
    }

    [Fact]
    public async Task StopBetweenFindings_TheNextOnesStayUntouched()
    {
        _f.Fs.AddFile(@"C:\Users\u\AppData\Roaming\other.txt");
        var result = await StopAfterMoves(5, Folder(5), _f.File(@"C:\Users\u\AppData\Roaming\other.txt"));

        Assert.True(result.Cancelled);
        Assert.Contains(result.Items, i => i is { Status: RemovalStatus.NotExecuted, ReasonCode: "Cancelled" });
    }

    [Fact]
    public async Task StopAfterOnlyRefusals_TheReasonIsKept_AndTheRunIsCancelled()
    {
        var folder = Folder(3);
        _f.Fs.MarkBusy(App + @"\f0");
        using var cancel = new CancellationTokenSource();
        _f.Fs.OnOperation = (operation, _) =>
        {
            if (operation == FakeFileSystemOperation.Move)
            {
                cancel.Cancel();
            }
        };

        var result = await _f.Executor().ExecuteAsync(new(_f.Targets, [folder]), _f.Index, cancellationToken: cancel.Token);

        var item = Assert.Single(result.Items);
        Assert.Equal((RemovalStatus.Failed, "Busy", 3, true), (item.Status, item.ReasonCode, item.Remaining, item.Interrupted));
        Assert.True(result.Cancelled);
    }

    [Fact]
    public async Task StopBeforeAnyMove_NothingIsTouched()
    {
        var folder = Folder(3);
        using var cancel = new CancellationTokenSource();
        _f.Fs.OnOperation = (operation, _) =>
        {
            if (operation == FakeFileSystemOperation.ListQuarantineSource || operation == FakeFileSystemOperation.GetQuarantineSource)
            {
                cancel.Cancel();
            }
        };
        var result = await _f.Executor().ExecuteAsync(new(_f.Targets, [folder]), _f.Index, cancellationToken: cancel.Token);

        Assert.Equal((RemovalStatus.NotExecuted, "Cancelled"), (result.Items[0].Status, result.Items[0].ReasonCode));
        Assert.True(result.Cancelled);
        Assert.True(_f.World.Mutations.IsEmpty);
    }

    [Fact]
    public async Task StopDuringTheWalkOfAWholeFolder_NothingIsTouched()
    {
        _f.Fs.AddFile(App + @"\a", "1").AddFile(App + @"\sub\b", "1");
        var folder = RemovalFixture.Whole(_f.File(App, true));
        using var cancel = new CancellationTokenSource();
        _f.Fs.OnOperation = (operation, _) =>
        {
            if (operation == FakeFileSystemOperation.EnumerateDirectory)
            {
                cancel.Cancel();
            }
        };

        var result = await _f.Executor().ExecuteAsync(new(_f.Targets, [folder]), _f.Index, cancellationToken: cancel.Token);

        Assert.True(cancel.IsCancellationRequested);
        Assert.Equal((RemovalStatus.NotExecuted, "Cancelled"), (result.Items[0].Status, result.Items[0].ReasonCode));
        Assert.True(result.Cancelled);
        Assert.True(_f.World.Mutations.IsEmpty);
    }

    [Fact]
    public async Task ElementProgress_IsReported_AndTheWorkPerElementDoesNotGrow()
    {
        async Task<(int Calls, RemovalProgress Last)> Run(int count)
        {
            var fixture = new RemovalStopTests();
            var folder = fixture.Folder(count);
            var calls = 0;
            var reports = new List<RemovalProgress>();
            fixture._f.Fs.OnOperation = (operation, _) =>
            {
                calls++;
                if (operation == FakeFileSystemOperation.Move)
                {
                    Thread.Sleep(count <= 10 ? 60 : 0); // past the 50 ms throttle
                }
            };
            await fixture._f.Executor().ExecuteAsync(new(fixture._f.Targets, [folder]), fixture._f.Index, new Reports(reports), Ct);
            return (calls, reports.LastOrDefault(r => r.ItemsTotal > 0)!);
        }

        var (_, last) = await Run(3);
        Assert.Equal((3, 3), (last.ItemsDone, last.ItemsTotal));
        var small = (await Run(100)).Calls;
        var large = (await Run(200)).Calls;
        Assert.True(large <= (2 * small) + 20, $"{small} -> {large}");
    }

    private sealed class Reports(List<RemovalProgress> values) : IProgress<RemovalProgress>
    {
        public void Report(RemovalProgress value) => values.Add(value);
    }
}
