using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Tests.Removal;
using static Uninstaller.Core.Tests.Quarantine.QuarantineWorld;

namespace Uninstaller.Core.Tests.Quarantine;

/// <summary>
/// BUG-041-01: a record of this run can be purged by the user as soon as its removal has finished; the age and limit runs still leave it
/// to a later start. Every test uses ONE store (a new one would be a new run). Fakes only (S-17).
/// </summary>
public sealed class QuarantineOwnRunPurgeTests
{
    private const string Source = @"D:\Games\Vendor\a.txt";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly QuarantineWorld _world = new QuarantineWorld().WithRoot(CRoot);
    private readonly QuarantineStore _store;

    public QuarantineOwnRunPurgeTests() => _store = _world.CreateStore();

    private QuarantineItemHandle Move(QuarantineSession session, string path = Source, long size = 10)
    {
        _world.Fs.AddFile(path, "a");
        var handle = session.Plan(File(path, size)).Item!;
        _world.Fs.Move(path, handle.SlotPath!);
        Assert.Null(session.Complete(handle, QuarantineOutcome.Moved));
        return handle;
    }

    private async Task<QuarantineRecord?> Record(Guid operationId) =>
        (await _store.EnumerateAsync(Ct)).SingleOrDefault(r => r.OperationId == operationId);

    private async Task<IReadOnlyList<QuarantineItem>> Items(Guid operationId) =>
        [.. (await Record(operationId))!.Parts.SelectMany(p => p.Items).OrderBy(i => i.Number)];

    private Task<QuarantinePurgeItemResult> Manual(QuarantineItem item) =>
        _store.PurgeItemAsync(item, QuarantinePurgeReasons.Manual, Ct);

    [Fact]
    public async Task RemovalFinished_TheUserPurgesAtOnce_AndTheRecordGoes()
    {
        var session = _store.OpenSession(Info());
        var handle = Move(session);
        session.End();

        var result = await Manual(Assert.Single(await Items(session.OperationId)));

        Assert.Equal(QuarantinePurgeStatus.Purged, result.Status);
        Assert.False(_world.Fs.Exists(handle.SlotPath!));
        Assert.Contains(_world.Journal.Entries, e => e.Kind == JournalActionKind.PurgedFromQuarantine && e.OperationId == session.OperationId);
        Assert.True(await _store.RemoveFinishedRecordAsync(session.OperationId, Ct));
        Assert.Null(await Record(session.OperationId));
    }

    [Fact]
    public async Task RemovalStillRunning_NothingIsPurged()
    {
        var session = _store.OpenSession(Info());
        var handle = Move(session);
        var item = Assert.Single(await Items(session.OperationId));

        var result = await Manual(item);

        Assert.Equal((QuarantinePurgeStatus.Skipped, "OperationInUse"), (result.Status, result.Detail));
        Assert.False(await _store.RemoveFinishedRecordAsync(session.OperationId, Ct));
        Assert.True(_world.Fs.Exists(handle.SlotPath!));
        Assert.Equal(QuarantineItemState.InQuarantine, Assert.Single(await Items(session.OperationId)).State);
    }

    [Theory]
    [InlineData(QuarantinePurgeReasons.Age)]
    [InlineData(QuarantinePurgeReasons.Limit)]
    [InlineData("something")]
    public async Task OnlyAManualPurgeTakesARecordOfThisRun(string reason)
    {
        var session = _store.OpenSession(Info());
        var handle = Move(session);
        session.End();

        var result = await _store.PurgeItemAsync(Assert.Single(await Items(session.OperationId)), reason, Ct);

        Assert.Equal(QuarantinePurgeStatus.Skipped, result.Status);
        Assert.True(_world.Fs.Exists(handle.SlotPath!));
    }

    [Fact]
    public async Task AgeAndLimitRuns_LeaveARecordOfThisRun()
    {
        _world.Settings.Current.Returns(new AppSettings
        {
            QuarantineFolder = CRoot, PreviousQuarantineFolders = new([]), QuarantineRetentionDays = 30, QuarantineLimitBytes = 1L << 30,
        });
        var session = _store.OpenSession(Info());
        var handle = Move(session, size: 2L << 30);
        session.End();
        _world.Clock.Advance(TimeSpan.FromDays(31));

        var byAge = await _store.PurgeExpiredAsync(Ct);
        var byLimit = await _store.PurgeOverLimitAsync(Ct);

        Assert.Equal((0, 0), (byAge.ItemsPurged, byLimit.Purge.ItemsPurged));
        Assert.True(_world.Fs.Exists(handle.SlotPath!));
        Assert.Equal(QuarantinePurgeStatus.Purged, (await Manual(Assert.Single(await Items(session.OperationId)))).Status);
    }

    [Fact]
    public async Task RestoreAndPurgeOfAFinishedRecord_ExcludeEachOther()
    {
        var session = _store.OpenSession(Info());
        var handle = Move(session);
        session.End();
        var item = Assert.Single(await Items(session.OperationId));

        using (await _store.BeginRestoreAsync(session.OperationId, Ct))
        {
            Assert.Equal(QuarantinePurgeStatus.Skipped, (await Manual(item)).Status);
            Assert.False(await _store.RemoveFinishedRecordAsync(session.OperationId, Ct));
            Assert.True(_world.Fs.Exists(handle.SlotPath!));
        }

        Task<IDisposable> restore;
        using (var purge = _store.TryBeginPurge(session.OperationId, byUser: true))
        {
            Assert.NotNull(purge);
            restore = _store.BeginRestoreAsync(session.OperationId, Ct);
            await Task.Delay(60, Ct);
            Assert.False(restore.IsCompleted);
        }

        (await restore.WaitAsync(TimeSpan.FromSeconds(10), Ct)).Dispose();
    }

    [Fact]
    public async Task PendingRebootAndUnfinishedItems_StayWithTheRecord()
    {
        var session = _store.OpenSession(Info());
        var done = Move(session);
        var pending = session.Plan(File(@"D:\Games\Vendor\b.txt")).Item!;
        _world.Fs.AddFile(pending.SlotPath!, "b");
        Assert.Null(session.Complete(pending, QuarantineOutcome.PendingReboot));
        var unfinished = session.Plan(File(@"D:\Games\Vendor\c.txt")).Item!;
        _world.Fs.AddFile(unfinished.SlotPath!, "c");
        session.End();

        var results = new List<QuarantinePurgeStatus>();
        foreach (var item in await Items(session.OperationId))
        {
            results.Add((await Manual(item)).Status);
        }

        Assert.Equal([QuarantinePurgeStatus.Purged, QuarantinePurgeStatus.Skipped, QuarantinePurgeStatus.Skipped], results);
        Assert.False(await _store.RemoveFinishedRecordAsync(session.OperationId, Ct));
        Assert.False(_world.Fs.Exists(done.SlotPath!));
        Assert.True(_world.Fs.Exists(pending.SlotPath!));
        Assert.True(_world.Fs.Exists(unfinished.SlotPath!));
        Assert.NotNull(await Record(session.OperationId));
    }

    [Fact]
    public async Task FinishedSession_WritesNothingMore_AndDoesNotBringARecordBack()
    {
        var session = _store.OpenSession(Info());
        var handle = Move(session);
        session.End();
        await Manual(Assert.Single(await Items(session.OperationId)));
        Assert.True(await _store.RemoveFinishedRecordAsync(session.OperationId, Ct));

        _world.Fs.AddFile(Source, "a");
        Assert.NotNull(session.Plan(File(Source)).Failure);
        Assert.NotNull(session.Complete(handle, QuarantineOutcome.Failed));

        Assert.Null(await Record(session.OperationId));
    }

    [Fact]
    public async Task EndedBetweenPlanAndComplete_TheItemStaysUnfinished_R21()
    {
        var session = _store.OpenSession(Info());
        _world.Fs.AddFile(Source, "a");
        var handle = session.Plan(File(Source)).Item!;
        session.End();

        Assert.NotNull(session.Complete(handle, QuarantineOutcome.Moved));
        Assert.NotNull(session.Plan(File(@"D:\Games\Vendor\b.txt")).Failure);

        Assert.True(_world.Fs.Exists(handle.ManifestPath));
        Assert.Equal(QuarantineItemState.Incomplete, Assert.Single(await Items(session.OperationId)).State);
    }

    // ---- through the real executor: however a removal ends, its record is purgeable right after ----

    public enum Ending
    {
        Normal,
        Cancelled,
        HandlerThrows,
        JournalFails,
    }

    [Theory]
    [InlineData(Ending.Normal)]
    [InlineData(Ending.Cancelled)]
    [InlineData(Ending.HandlerThrows)]
    [InlineData(Ending.JournalFails)]
    public async Task HoweverTheRemovalEnds_ItsRecordIsPurgeableAtOnce_AndNotBefore(Ending ending)
    {
        var f = new RemovalFixture();
        var store = f.World.CreateStore();
        f.Fs.AddFile(RemovalFixture.App + @"\a", "a");
        f.Fs.AddFile(RemovalFixture.App + @"\b", "b");
        using var cts = new CancellationTokenSource();
        var handler = new Probe(store, ending, cts);
        var journal = new FailingJournal(f.World.Journal, () => ending == Ending.JournalFails && handler.Calls > 0);
        var executor = new RemovalExecutor(f.Fs, f.Registry, f.World.System.Environment, f.Normalizer, f.Guard, store, journal, [handler], f.Log);

        await executor.ExecuteAsync(
            new(f.Targets, [f.File(RemovalFixture.App + @"\a"), f.File(RemovalFixture.App + @"\b")]), f.Index, cancellationToken: cts.Token);

        Assert.Equal(QuarantinePurgeStatus.Skipped, handler.DuringTheRun); // the reverse case: not while the removal works
        var record = Assert.Single(await store.EnumerateAsync(Ct));
        Assert.False(store.IsOperationLive(record.OperationId));
        var item = record.Parts.SelectMany(p => p.Items).First(i => i.State == QuarantineItemState.InQuarantine);
        journal.Healed = true;
        Assert.Equal(QuarantinePurgeStatus.Purged, (await store.PurgeItemAsync(item, QuarantinePurgeReasons.Manual, Ct)).Status);
    }

    /// <summary>Moves the file, tries to purge it from inside the running removal, then ends the run in the asked way.</summary>
    private sealed class Probe(QuarantineStore store, Ending ending, CancellationTokenSource cts) : IRemovalHandler
    {
        private readonly FileRemovalHandler _files = new();

        public int Calls { get; private set; }

        public QuarantinePurgeStatus? DuringTheRun { get; private set; }

        public bool CanHandle(FindingTarget target) => _files.CanHandle(target);

        public async Task<RemovalOutcome> RemoveAsync(RemovalAction action, QuarantineSession session)
        {
            var outcome = await _files.RemoveAsync(action, session);
            if (++Calls == 1)
            {
                var record = Assert.Single(await store.EnumerateAsync(Ct));
                DuringTheRun = (await store.PurgeItemAsync(record.Parts[0].Items[0], QuarantinePurgeReasons.Manual, Ct)).Status;
                if (ending == Ending.Cancelled)
                {
                    cts.Cancel();
                }
            }
            else if (ending == Ending.HandlerThrows)
            {
                throw new InvalidOperationException("boom");
            }

            return outcome;
        }
    }

    private sealed class FailingJournal(IJournal inner, Func<bool> fails) : IJournal
    {
        public bool Healed { get; set; }

        public Task<JournalWriteResult> WriteAsync(JournalEntry entry, CancellationToken cancellationToken = default) =>
            fails() && !Healed
                ? Task.FromResult(new JournalWriteResult(IoErrorKind.AccessDenied))
                : inner.WriteAsync(entry, cancellationToken);

        public Task<JournalReadResult> ReadAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(from, to, cancellationToken);
    }
}
