using System.Diagnostics;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Safety;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Removal.RemovalFixture;

namespace Uninstaller.Core.Tests.Removal;

[Collection(PerformanceCollection.Name)]
public sealed class RemovalExecutorTests
{
    private readonly RemovalFixture _f = new();

    [Fact]
    public async Task OrderAndRecheck_OneSessionPerOwner_DuplicatesNotReplayed()
    {
        var a = _f.File(App + @"\a");
        var b = _f.File(App + @"\b", owner: _f.Targets.Additional[0]);
        _f.Fs.AddFile(App + @"\a", "123").AddFile(App + @"\b", "45");
        _f.Registry.AddKey(Cu, View, Key + @"\Sub").AddValue(Cu, View, Run, "App", RegistryValue.String(Exe));
        var key = _f.Reg();
        var value = _f.Reg(Run, "App");
        var calls = new List<(FindingTarget, SafetyContext)>();
        var guard = Substitute.For<ISafetyGuard>();
        guard.Recheck(Arg.Any<FindingTarget>(), Arg.Any<SafetyContext>()).Returns(c =>
        {
            calls.Add((c.Arg<FindingTarget>(), c.Arg<SafetyContext>()));
            return SafetyVerdict.Allow(c.Arg<FindingTarget>());
        });
        var result = await _f.Executor(guard).ExecuteAsync(new(_f.Targets, [b, key, a, value, a]), _f.Index, cancellationToken: Ct);
        Assert.Equal([value.Target, key.Target, _f.Reg(Key + @"\Sub").Target, b.Target, a.Target], calls.Select(c => c.Item1));
        Assert.All(calls, c => Assert.Same(_f.Targets, c.Item2.Targets));
        Assert.Equal(4, result.Total.Counts[RemovalStatus.Quarantined]);
        Assert.Equal(RemovalStatus.AlreadyAbsent, result.Items[^1].Status);
        Assert.Equal(5, result.Total.MovedBytes);
        Assert.Equal(2, result.ByTarget[b.Owner].MovedBytes);
        var journal = _f.World.Journal.Entries;
        Assert.Equal(2, journal.Count(e => e.Kind == JournalActionKind.RemovalStarted));
        Assert.Equal(2, journal.Count(e => e.Kind == JournalActionKind.RemovalFinished));
        Assert.Equal(["App", @"HKCU\" + Key, App + @"\b", App + @"\a"], journal.Where(e => e.Kind == JournalActionKind.RemovalPlanned)
            .Select(e => e.Target!.ValueName ?? e.Target.Path));
        Assert.Contains(journal, e => e.Kind == JournalActionKind.RemovalItemResult && e.Data["sizeBytes"] == "3");
        Assert.False(_f.Fs.Exists(App + @"\a"));
        Assert.False(_f.Registry.KeyExists(Cu, View, Key));
        Assert.Equal(2, _f.World.Mutations.All.Count(m => m.Target.EndsWith(".reg", StringComparison.Ordinal) && m.Kind == MutationKind.WriteFileAtomic));
    }

    [Fact]
    public async Task InvalidPlan_EmptyOrPermanent_NoWrites()
    {
        var executor = _f.Executor();
        Assert.Empty((await executor.ExecuteAsync(new(_f.Targets, []), _f.Index, cancellationToken: Ct)).Items);
        var result = await executor.ExecuteAsync(new(_f.Targets, [_f.File(App)], QuarantineMode.PermanentByUserChoice), _f.Index, cancellationToken: Ct);
        Assert.Equal("UnsupportedMode", result.FailureCode);
        Assert.Empty(_f.World.Journal.Entries);
        Assert.True(_f.World.Mutations.IsEmpty);
    }

    [Fact]
    public async Task InvalidItemsAndMissingIndex_NoRechecksOrSessions()
    {
        var skipped = _f.File(App).WithSkipReason(SkipReason.Create(SkipReasonKind.VolumeNotSupported));
        var guard = Substitute.For<ISafetyGuard>();
        // The test fixture registers no handler of services: ServiceTarget is selectable but unsupported here (UnsupportedKind).
        var plan = new RemovalPlan(_f.Targets, [skipped, new RemovalFixture().File(App), _f.Find(new ServiceTarget("svc"))]);
        var executor = _f.Executor(guard);
        foreach (var index in new[] { null, new RemovalFixture().Index })
        {
            var missing = await executor.ExecuteAsync(plan, index, cancellationToken: Ct);
            Assert.All(missing.Items, item => Assert.Equal("MissingSafetyData", item.ReasonCode));
        }

        var valid = await executor.ExecuteAsync(plan, _f.Index, cancellationToken: Ct);
        Assert.Equal(["NotSelectable", "UnknownOwner", "UnsupportedKind"], valid.Items.Select(i => i.ReasonCode));
        Assert.Empty(guard.ReceivedCalls());
        Assert.DoesNotContain(_f.World.Journal.Entries, e => e.OperationId.HasValue);
    }

    /// <summary>F-051 (replaces R1-5 of F-033 by the spec): a task finding is selectable now, but without a handler of tasks it is refused
    /// as an unsupported kind, with no mutation and no journal entry.</summary>
    [Fact]
    public async Task TaskFinding_WithoutAHandler_IsUnsupported_NoMutationsNoJournal()
    {
        var plan = new RemovalPlan(_f.Targets, [_f.Find(new ScheduledTaskTarget(@"\Vendor\Task"))]);

        var result = await _f.Executor().ExecuteAsync(plan, _f.Index, cancellationToken: Ct);

        Assert.Equal(["UnsupportedKind"], result.Items.Select(i => i.ReasonCode));
        Assert.True(_f.World.Mutations.IsEmpty);
        Assert.DoesNotContain(_f.World.Journal.Entries, e => e.OperationId.HasValue); // only the "skipped" record, no operation
    }

    /// <summary>F-052: a firewall rule is selectable; without its handler in the executor it is refused as an unsupported kind — no mutation and no operation in the journal.</summary>
    [Fact]
    public async Task FirewallFinding_WithoutItsHandler_IsUnsupported_NoMutationsNoJournal()
    {
        var plan = new RemovalPlan(_f.Targets, [_f.Find(new FirewallRuleTarget("rule"))]);

        var result = await _f.Executor().ExecuteAsync(plan, _f.Index, cancellationToken: Ct);

        Assert.Equal(["UnsupportedKind"], result.Items.Select(i => i.ReasonCode));
        Assert.True(_f.World.Mutations.IsEmpty);
        Assert.DoesNotContain(_f.World.Journal.Entries, e => e.OperationId.HasValue);
    }

    [Fact]
    public async Task CheckAndHandlerExceptions_AreLocal_CancelFinishesCurrent()
    {
        using var cancel = new CancellationTokenSource();
        var items = Enumerable.Range(1, 6).Select(i => _f.File(App + @"\" + i)).ToArray();
        foreach (var item in items)
        {
            _f.Fs.AddFile(((FileSystemTarget)item.Target).Path.Value);
        }

        var guard = Substitute.For<ISafetyGuard>();
        var calls = new List<FindingTarget>();
        guard.Recheck(Arg.Any<FindingTarget>(), Arg.Any<SafetyContext>()).Returns(c =>
        {
            var target = c.Arg<FindingTarget>();
            calls.Add(target);
            return target == items[0].Target ? throw new InvalidOperationException() : SafetyVerdict.Allow(target);
        });
        var handler = Substitute.For<IRemovalHandler>();
        handler.CanHandle(Arg.Any<FindingTarget>()).Returns(true);
        handler.RemoveAsync(Arg.Any<RemovalAction>(), Arg.Any<QuarantineSession>()).Returns(c =>
        {
            var item = c.Arg<RemovalAction>().Finding;
            if (item == items[1])
            {
                throw new InvalidOperationException();
            }

            if (item == items[3])
            {
                cancel.Cancel();
            }

            return Task.FromResult(new RemovalOutcome(RemovalStatus.Quarantined));
        });
        var result = await _f.Executor(guard, handler: handler).ExecuteAsync(new(_f.Targets, [.. items]), _f.Index, cancellationToken: cancel.Token);
        Assert.True(result.Cancelled);
        Assert.Equal(items.Take(4).Select(f => f.Target), calls);
        Assert.Equal([RemovalStatus.Skipped, RemovalStatus.Failed, RemovalStatus.Quarantined, RemovalStatus.Quarantined,
            RemovalStatus.NotExecuted, RemovalStatus.NotExecuted], result.Items.Select(i => i.Status));
        Assert.Equal(JournalActionKind.RemovalFinished, _f.World.Journal.Entries[^1].Kind);
    }

    [Theory]
    [InlineData(JournalActionKind.RemovalPlanned)]
    [InlineData(JournalActionKind.RemovalActionResult)]
    public async Task JournalBarrier_StopsPlanAndPreservesActualOutcome(JournalActionKind fail)
    {
        var journal = Substitute.For<IJournal>();
        journal.WriteAsync(Arg.Any<JournalEntry>(), Arg.Any<CancellationToken>()).Returns(c =>
            c.Arg<JournalEntry>().Kind != fail ? JournalWriteResult.Success : fail == JournalActionKind.RemovalPlanned
                ? new JournalWriteResult(IoErrorKind.AccessDenied) : throw new InvalidOperationException());
        _f.Fs.AddFile(App + @"\a", "123").AddFile(App + @"\b");
        var result = await _f.Executor(journal: journal).ExecuteAsync(new(_f.Targets, [_f.File(App + @"\a"), _f.File(App + @"\b")]),
            _f.Index, cancellationToken: Ct);
        Assert.Equal("JournalUnavailable", result.FailureCode);
        Assert.Equal(RemovalStatus.NotExecuted, result.Items[1].Status);
        Assert.Equal(fail == JournalActionKind.RemovalPlanned, _f.Fs.Exists(App + @"\a"));
        Assert.Equal(fail == JournalActionKind.RemovalPlanned ? 0 : 3, result.Total.MovedBytes);
        Assert.True(_f.Fs.Exists(App + @"\b"));
    }

    [Fact]
    public async Task ThousandFiles_ThrottledProgress()
    {
        var items = Enumerable.Range(0, 1000).Select(i => _f.File(App + @"\" + i)).ToArray();
        foreach (var item in items)
        {
            _f.Fs.AddFile(((FileSystemTarget)item.Target).Path.Value);
        }

        var progress = new Reports();
        var timer = Stopwatch.StartNew();
        var result = await _f.Executor().ExecuteAsync(new(_f.Targets, [.. items]), _f.Index, progress, Ct);
        timer.Stop();
        TestContext.Current.TestOutputHelper?.WriteLine($"1000 findings in one folder: {timer.Elapsed.TotalMilliseconds:F0} ms.");
        Assert.Equal(1000, result.Total.Counts[RemovalStatus.Quarantined]);
        Assert.Equal(1000, progress.Values[^1].Current);
        Assert.True(progress.Values.Count <= timer.Elapsed.TotalMilliseconds / 50 + 1);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(2), timer.Elapsed.ToString());
    }

    private sealed class Reports : IProgress<RemovalProgress>
    {
        public List<RemovalProgress> Values { get; } = [];
        public void Report(RemovalProgress value) => Values.Add(value);
    }
}
