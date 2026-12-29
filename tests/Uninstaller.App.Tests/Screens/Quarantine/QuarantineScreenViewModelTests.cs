using System.Diagnostics;
using System.IO;
using NSubstitute;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Screens.Quarantine;
using Uninstaller.App.Tests.Localization;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Settings;
using static Uninstaller.App.Tests.Screens.Quarantine.QuarantineRig;

namespace Uninstaller.App.Tests.Screens.Quarantine;

/// <summary>F-043: the quarantine screen ViewModel on fakes (S-17: no real restore or purge).</summary>
[Collection(CultureCollection.Name)]
public sealed class QuarantineScreenViewModelTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
    private readonly CultureScope _culture = new();
    private readonly QuarantineRig _rig = new();

    public void Dispose() => _culture.Dispose();

    private QuarantineScreenViewModel Vm => _rig.Vm;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private QuarantineRecord AddRecord(string name, DateTimeOffset started, QuarantineRecordFlags flags = QuarantineRecordFlags.None, params QuarantineItem[] items)
    {
        var record = Record(items.Length > 0 ? items[0].OperationId : Guid.NewGuid(), name, started, flags, items);
        _rig.Records.Add(record);
        return record;
    }

    private async Task<QuarantineRecordRow> Select(QuarantineRecord record)
    {
        await Vm.LoadAsync();
        var row = Vm.Rows.Single(r => r.Record.OperationId == record.OperationId);
        Vm.SelectedRow = row;
        return row;
    }

    private static (Guid Op, QuarantineItem[] Items) Items(params (QuarantineItemKind Kind, string Source, QuarantineItemState State)[] specs)
    {
        var op = Guid.NewGuid();
        return (op, [.. specs.Select((s, i) => Item(op, i + 1, s.Kind, s.Source, s.State))]);
    }

    private QuarantineRecord SimpleRecord(string name = "Alpha", DateTimeOffset? started = null) =>
        AddRecord(name, started ?? T0, items: Items((QuarantineItemKind.File, @"C:\A\a.txt", QuarantineItemState.InQuarantine)).Items);

    // ---- AC-1, AC-15 ----

    [Fact]
    public async Task Load_NewestFirst_ShowsProgramDateSize_FromManifests_AC1()
    {
        SimpleRecord("Old", T0.AddDays(-5));
        SimpleRecord("New", T0);
        SimpleRecord("Mid", T0.AddDays(-2));

        await Vm.LoadAsync();

        Assert.Equal(["New", "Mid", "Old"], Vm.Rows.Select(r => r.Name));
        Assert.Equal(_rig.L.FormatSize(1000), Vm.Rows[0].SizeText);
        Assert.Equal(_rig.L.FormatDateTime(T0.LocalDateTime), Vm.Rows[0].DateText);
        Assert.False(Vm.IsEmpty);
    }

    [Fact]
    public async Task Load_NoRecords_EmptyState_NoActions_AC15()
    {
        await Vm.LoadAsync();

        Assert.True(Vm.IsEmpty);
        Assert.False(Vm.ShowActions);
        Assert.False(Vm.RestoreCommand.CanExecute(null));
        Assert.False(Vm.PurgeCommand.CanExecute(null));
    }

    // ---- AC-2 ----

    [Fact]
    public async Task Reconciling_ActionsOff_ThenOn_ReportShown_AC2()
    {
        var record = SimpleRecord();
        _rig.Reconcile = new TaskCompletionSource<QuarantineReconcileReport>(TaskCreationOptions.RunContinuationsAsynchronously);

        var load = Vm.LoadAsync();
        Assert.True(Vm.IsReconciling);
        Vm.SelectedRow = Vm.Rows.Single();
        Assert.False(Vm.RestoreCommand.CanExecute(null));
        Assert.False(Vm.PurgeCommand.CanExecute(null));

        _rig.Reconcile.SetResult(new QuarantineReconcileReport(3, 1, 1, 1, 0, 0));
        await load;

        Assert.False(Vm.IsReconciling);
        Assert.NotNull(Vm.ReportText);
        Assert.True(Vm.RestoreCommand.CanExecute(null));
        Assert.Equal(record.OperationId, Vm.SelectedRow!.Record.OperationId);
    }

    // ---- AC-3 ----

    [Fact]
    public async Task Load_500Records_Fast_AC3()
    {
        for (var i = 0; i < 500; i++)
        {
            SimpleRecord("P" + i, T0.AddMinutes(-i));
        }

        var watch = Stopwatch.StartNew();
        await Vm.LoadAsync();
        watch.Stop();

        Assert.Equal(500, Vm.Rows.Count);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), watch.Elapsed.ToString());
    }

    // ---- AC-4, AC-10 ----

    [Theory]
    [InlineData("untrusted")]
    [InlineData("damaged")]
    [InlineData("incompatible")]
    [InlineData("live")]
    public async Task BlockedRecord_BadgeAndExplanation_NoCalls_AC4_AC10(string kind)
    {
        var flags = kind switch
        {
            "untrusted" => QuarantineRecordFlags.Untrusted,
            "damaged" => QuarantineRecordFlags.Damaged,
            "incompatible" => QuarantineRecordFlags.IncompatibleVersion,
            _ => QuarantineRecordFlags.None,
        };
        var record = AddRecord("Blocked", T0, flags, Items((QuarantineItemKind.File, @"C:\B\b.txt", QuarantineItemState.InQuarantine)).Items);
        _rig.Store.IsOperationLive(record.OperationId).Returns(kind == "live");

        var row = await Select(record);

        Assert.NotEmpty(row.Badges);
        Assert.NotNull(Vm.DisabledExplanation);
        Assert.False(Vm.RestoreCommand.CanExecute(null));
        Assert.False(Vm.PurgeCommand.CanExecute(null));
        Vm.RestoreCommand.Execute(null);
        Vm.PurgeCommand.Execute(null);
        await _rig.Restore.DidNotReceiveWithAnyArgs().RestoreAsync(default!, default, Ct);
        await _rig.Store.DidNotReceiveWithAnyArgs().PurgeItemAsync(default!, default!, Ct);
        Assert.Empty(_rig.Dialogs.Shown);
    }

    // ---- AC-5 ----

    [Fact]
    public async Task PurgeSkipsPendingUnfinishedPurged_OnlyInQuarantineSent_ReasonVisible_AC5()
    {
        var (op, items) = Items(
            (QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.InQuarantine),
            (QuarantineItemKind.File, @"C:\A\2.txt", QuarantineItemState.PendingReboot),
            (QuarantineItemKind.File, @"C:\A\3.txt", QuarantineItemState.Incomplete),
            (QuarantineItemKind.File, @"C:\A\4.txt", QuarantineItemState.Purged));
        var record = AddRecord("Alpha", T0, items: items);
        await Select(record);
        _rig.Dialogs.Answer = d => d.Buttons.FirstOrDefault(b => b.IsDanger) ?? d.Buttons.First(b => b.IsCancel);

        Assert.All(Vm.ItemRows.Skip(1), r => Assert.False(string.IsNullOrEmpty(r.DisabledText)));
        await Vm.PurgeCommand.ExecuteAsync(null);

        await _rig.Store.Received(1).PurgeItemAsync(items[0], QuarantinePurgeReasons.Manual, Arg.Any<CancellationToken>());
        await _rig.Store.DidNotReceive().PurgeItemAsync(Arg.Is<QuarantineItem>(i => i.Number > 1), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    // ---- AC-6 ----

    [Fact]
    public async Task NestedRegistryKeys_ParentMarkedAutomatically_UncheckingParentClearsNested_AC6()
    {
        var (op, items) = Items(
            (QuarantineItemKind.RegistryKey, @"HKCU\Software\A", QuarantineItemState.InQuarantine),
            (QuarantineItemKind.RegistryKey, @"HKCU\Software\A\B", QuarantineItemState.InQuarantine),
            (QuarantineItemKind.RegistryKey, @"HKCU\Software\AB", QuarantineItemState.InQuarantine));
        var record = AddRecord("Alpha", T0, items: items);
        await Select(record);
        _rig.Restore.RestoreAsync(default!, default, Ct).ReturnsForAnyArgs(Summary((items[0], new(RestoreStatus.Restored)), (items[1], new(RestoreStatus.Restored))));

        Vm.ItemRows[1].IsChecked = true;

        Assert.True(Vm.ItemRows[0].IsChecked);
        Assert.True(Vm.ItemRows[0].IsAuto);
        Assert.NotNull(Vm.ItemRows[0].NoteText);
        Assert.False(Vm.ItemRows[2].IsChecked); // "AB" is not inside "A"
        await Vm.RestoreCommand.ExecuteAsync(null);
        var request = _rig.Restore.ReceivedCalls().Select(c => (RestoreRequest)c.GetArguments()[0]!).Single();
        Assert.Equal(new HashSet<RestoreId> { Id(items[0]), Id(items[1]) }, request.Selection!.ToHashSet());

        await Vm.LoadAsync();
        Vm.SelectedRow = Vm.Rows[0];
        Vm.ItemRows[1].IsChecked = true;
        Vm.ItemRows[0].IsChecked = false;
        Assert.False(Vm.ItemRows[1].IsChecked);
    }

    [Fact]
    public async Task Purge_AutoMarkedParentIsNotPurged_CountMatchesSet_S1()
    {
        var (op, items) = Items(
            (QuarantineItemKind.RegistryKey, @"HKCU\Software\A", QuarantineItemState.InQuarantine),
            (QuarantineItemKind.RegistryKey, @"HKCU\Software\A\B", QuarantineItemState.InQuarantine));
        var record = AddRecord("Alpha", T0, items: items);
        await Select(record);
        Vm.ItemRows[1].IsChecked = true;
        _rig.Dialogs.Answer = d => d.Buttons.FirstOrDefault(b => b.IsDanger) ?? d.Buttons.First(b => b.IsCancel);

        await Vm.PurgeCommand.ExecuteAsync(null);

        var confirm = _rig.Dialogs.Shown[0];
        Assert.Contains(_rig.L.Plural("Quarantine.Items", 1), confirm.Message, StringComparison.Ordinal);
        Assert.Contains(_rig.L.FormatSize(1000), confirm.Message, StringComparison.Ordinal);
        await _rig.Store.Received(1).PurgeItemAsync(Arg.Any<QuarantineItem>(), QuarantinePurgeReasons.Manual, Arg.Any<CancellationToken>());
        await _rig.Store.Received(1).PurgeItemAsync(items[1], Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    // ---- AC-7 ----

    [Fact]
    public async Task Restore_PolicySkip_SummaryWithCountersAndReasons_ListReloaded_AC7()
    {
        var (op, items) = Items(
            (QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.InQuarantine),
            (QuarantineItemKind.RegistryKey, @"HKCU\Software\A", QuarantineItemState.InQuarantine));
        var record = AddRecord("Alpha", T0, items: items);
        await Select(record);
        _rig.Restore.RestoreAsync(default!, default, Ct).ReturnsForAnyArgs(Summary(
            (items[0], new(RestoreStatus.Restored)), (items[1], new(RestoreStatus.Conflict, "KeyExists"))));

        await Vm.RestoreCommand.ExecuteAsync(null);

        var request = _rig.Restore.ReceivedCalls().Select(c => (RestoreRequest)c.GetArguments()[0]!).Single();
        Assert.Equal(FileConflictPolicy.Skip, request.Policy);
        Assert.Equal(record.OperationId, request.OperationId);
        var summary = _rig.Dialogs.Shown.Single();
        Assert.Contains(_rig.L.FormatEnum(RestoreStatus.Conflict), summary.Message, StringComparison.Ordinal);
        Assert.Contains(summary.Details, d => d.Explanation == _rig.L["Quarantine.Reason.KeyExists"]);
        await _rig.Store.Received(2).EnumerateAsync(Arg.Any<CancellationToken>());
        Assert.False(Vm.IsBusy);
    }

    [Fact]
    public async Task Restore_CancelBetweenItems_StopsAndShowsSummary_AC7()
    {
        var (op, items) = Items((QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.InQuarantine));
        var record = AddRecord("Alpha", T0, items: items);
        await Select(record);
        CancellationToken seen = default;
        _rig.Restore.RestoreAsync(default!, default, Ct).ReturnsForAnyArgs(async call =>
        {
            seen = call.Arg<CancellationToken>();
            try
            {
                await Task.Delay(Timeout.Infinite, seen);
            }
            catch (OperationCanceledException)
            {
            }

            return new RestoreSummary([], new Dictionary<RestoreStatus, int>(), true);
        });

        var run = Vm.RestoreCommand.ExecuteAsync(null);
        Assert.True(Vm.IsBusy);
        Vm.CancelCommand.Execute(null);
        await run;

        Assert.True(seen.IsCancellationRequested);
        Assert.Single(_rig.Dialogs.Shown);
        Assert.False(Vm.IsBusy);
    }

    // ---- The toast (docs/ui/DESIGN.md): only after a clean result ----

    [Theory]
    [InlineData(RestoreStatus.Restored, true)]
    [InlineData(RestoreStatus.Conflict, false)]
    public async Task Restore_ToastOnlyWhenEverythingCameBack(RestoreStatus second, bool toast)
    {
        var (op, items) = Items(
            (QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.InQuarantine),
            (QuarantineItemKind.File, @"C:\A\2.txt", QuarantineItemState.InQuarantine));
        await Select(AddRecord("Alpha", T0, items: items));
        _rig.Restore.RestoreAsync(default!, default, Ct).ReturnsForAnyArgs(Summary(
            (items[0], new(RestoreStatus.Restored)), (items[1], new(second, toast ? null : "KeyExists"))));

        await Vm.RestoreCommand.ExecuteAsync(null);

        Assert.Equal(toast, _rig.Notices.Toast is not null);
    }

    // ---- AC-8 ----

    [Fact]
    public async Task KeepBothOffered_OnlyForFileConflicts_RetrySendsOnlyThoseFiles_AC8()
    {
        var (op, items) = Items(
            (QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.InQuarantine),
            (QuarantineItemKind.RegistryKey, @"HKCU\Software\A", QuarantineItemState.InQuarantine));
        var record = AddRecord("Alpha", T0, items: items);
        await Select(record);
        var keepBoth = _rig.L["Quarantine.Result.RetryKeepBoth"];
        _rig.Restore.RestoreAsync(default!, default, Ct).ReturnsForAnyArgs(
            Summary((items[0], new(RestoreStatus.Conflict, "PathExists")), (items[1], new(RestoreStatus.Conflict, "KeyExists"))),
            Summary((items[0], new(RestoreStatus.Renamed, ActualPath: @"C:\A\1 (2).txt"))));
        _rig.Dialogs.Answer = d => _rig.Button(d, keepBoth) ?? d.Buttons.First(b => b.IsCancel);

        await Vm.RestoreCommand.ExecuteAsync(null);

        var requests = _rig.Restore.ReceivedCalls().Select(c => (RestoreRequest)c.GetArguments()[0]!).ToList();
        Assert.Equal(2, requests.Count);
        Assert.Equal(FileConflictPolicy.KeepBoth, requests[1].Policy);
        Assert.Equal([Id(items[0])], requests[1].Selection);
        Assert.Contains(_rig.Dialogs.Shown[0].Buttons, b => b.Label == keepBoth);
        Assert.DoesNotContain(_rig.Dialogs.Shown[1].Buttons, b => b.Label == keepBoth); // nothing file-conflicting is left
    }

    [Fact]
    public async Task RegistryConflictOnly_NoKeepBoth_AC8()
    {
        var (op, items) = Items((QuarantineItemKind.RegistryKey, @"HKCU\Software\A", QuarantineItemState.InQuarantine));
        var record = AddRecord("Alpha", T0, items: items);
        await Select(record);
        _rig.Restore.RestoreAsync(default!, default, Ct).ReturnsForAnyArgs(Summary((items[0], new(RestoreStatus.Conflict, "KeyExists"))));

        await Vm.RestoreCommand.ExecuteAsync(null);

        Assert.DoesNotContain(_rig.Dialogs.Shown.Single().Buttons, b => b.Label == _rig.L["Quarantine.Result.RetryKeepBoth"]);
    }

    // ---- AC-9 ----

    [Fact]
    public async Task CatalogUnavailable_ReasonAndRetry_RetryLoadsCatalogThenRequestsOnlyRejected_AC9()
    {
        var (op, items) = Items(
            (QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.InQuarantine),
            (QuarantineItemKind.File, @"C:\A\2.txt", QuarantineItemState.InQuarantine),
            (QuarantineItemKind.RegistryKey, @"HKCU\Software\A", QuarantineItemState.InQuarantine));
        var record = AddRecord("Alpha", T0, items: items);
        await Select(record);
        var retry = _rig.L["Quarantine.Result.RetryCatalog"];
        var s05 = new RestoreOutcome(RestoreStatus.Rejected, "IndexUnavailable", Rule: SafetyRuleId.S05);
        _rig.Restore.RestoreAsync(default!, default, Ct).ReturnsForAnyArgs(
            Summary((items[0], s05), (items[1], s05), (items[2], new(RestoreStatus.Restored))),
            Summary((items[0], new(RestoreStatus.Restored)), (items[1], new(RestoreStatus.Restored))));
        _rig.Catalog.EnsureLoadedAsync(Ct).ReturnsForAnyArgs(true);
        _rig.Dialogs.Answer = d => _rig.Button(d, retry) ?? d.Buttons.First(b => b.IsCancel);

        await Vm.RestoreCommand.ExecuteAsync(null);

        var first = _rig.Dialogs.Shown[0];
        Assert.Contains(first.Details, d => d.Explanation!.Contains("S-05", StringComparison.Ordinal));
        await _rig.Catalog.Received(1).EnsureLoadedAsync(Arg.Any<CancellationToken>());
        var requests = _rig.Restore.ReceivedCalls().Select(c => (RestoreRequest)c.GetArguments()[0]!).ToList();
        Assert.Equal(new HashSet<RestoreId> { Id(items[0]), Id(items[1]) }, requests[1].Selection!.ToHashSet());
        Assert.Equal(FileConflictPolicy.Skip, requests[1].Policy);
    }

    // ---- AC-11, AC-12 ----

    [Fact]
    public async Task Purge_ConfirmationDangerCancelDefault_CancelCallsNothing_AC11()
    {
        var (op, items) = Items((QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.InQuarantine));
        var record = AddRecord("Alpha", T0, items: items);
        await Select(record);

        await Vm.PurgeCommand.ExecuteAsync(null); // default answer: Cancel

        var confirm = _rig.Dialogs.Shown.Single();
        Assert.True(confirm.DefaultButton!.IsCancel);
        Assert.Contains(confirm.Buttons, b => b.IsDanger && b.Label == _rig.L["Quarantine.Purge.Confirm"]);
        Assert.Contains("Alpha", confirm.Message, StringComparison.Ordinal);
        await _rig.Store.DidNotReceiveWithAnyArgs().PurgeItemAsync(default!, default!, Ct);
    }

    [Fact]
    public async Task Purge_Confirmed_BusyItemReported_OthersPurged_ListReloaded_AC12()
    {
        var (op, items) = Items(
            (QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.InQuarantine),
            (QuarantineItemKind.File, @"C:\A\2.txt", QuarantineItemState.InQuarantine));
        var record = AddRecord("Alpha", T0, items: items);
        await Select(record);
        _rig.Store.PurgeItemAsync(items[1], Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new QuarantinePurgeItemResult(QuarantinePurgeStatus.Busy));
        _rig.Dialogs.Answer = d => d.Buttons.FirstOrDefault(b => b.IsDanger) ?? d.Buttons.First(b => b.IsCancel);

        await Vm.PurgeCommand.ExecuteAsync(null);

        var result = _rig.Dialogs.Shown[1];
        Assert.Contains(_rig.L.FormatEnum(QuarantinePurgeStatus.Busy), result.Message, StringComparison.Ordinal);
        Assert.Contains(result.Details, d => d.Label.Contains(@"C:\A\2.txt", StringComparison.Ordinal));
        await _rig.Store.Received(1).PurgeItemAsync(items[0], QuarantinePurgeReasons.Manual, Arg.Any<CancellationToken>());
        await _rig.Store.Received(2).EnumerateAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PurgeAll_ConfirmedTakesEveryAllowedRecord_PendingItemLeft_CancelCallsNothing()
    {
        var (_, first) = Items(
            (QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.InQuarantine),
            (QuarantineItemKind.File, @"C:\A\2.txt", QuarantineItemState.PendingReboot));
        var (_, second) = Items((QuarantineItemKind.File, @"C:\B\1.txt", QuarantineItemState.InQuarantine));
        AddRecord("Alpha", T0, items: first);
        AddRecord("Beta", T0.AddMinutes(-1), items: second);
        await Vm.LoadAsync();

        Assert.True(Vm.CanPurgeAll);
        await Vm.PurgeAllCommand.ExecuteAsync(null); // default answer: Cancel
        await _rig.Store.DidNotReceiveWithAnyArgs().PurgeItemAsync(default!, default!, Ct);

        _rig.Dialogs.Answer = d => d.Buttons.FirstOrDefault(b => b.IsDanger) ?? d.Buttons.First(b => b.IsCancel);
        await Vm.PurgeAllCommand.ExecuteAsync(null);

        await _rig.Store.Received(1).PurgeItemAsync(first[0], QuarantinePurgeReasons.Manual, Arg.Any<CancellationToken>());
        await _rig.Store.Received(1).PurgeItemAsync(second[0], QuarantinePurgeReasons.Manual, Arg.Any<CancellationToken>());
        await _rig.Store.DidNotReceive().PurgeItemAsync(first[1], Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PurgeAll_TakesFinishedRecords_NotTheOneWhoseRemovalStillRuns_BUG_041_01()
    {
        var (_, finished) = Items((QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.InQuarantine));
        var (running, live) = Items((QuarantineItemKind.File, @"C:\B\1.txt", QuarantineItemState.InQuarantine));
        AddRecord("Alpha", T0, items: finished);
        AddRecord("Beta", T0.AddMinutes(-1), items: live);
        _rig.Store.IsOperationLive(running).Returns(true);
        await Vm.LoadAsync();
        _rig.Dialogs.Answer = d => d.Buttons.FirstOrDefault(b => b.IsDanger) ?? d.Buttons.First(b => b.IsCancel);

        await Vm.PurgeAllCommand.ExecuteAsync(null);

        await _rig.Store.Received(1).PurgeItemAsync(finished[0], QuarantinePurgeReasons.Manual, Arg.Any<CancellationToken>());
        await _rig.Store.DidNotReceive().PurgeItemAsync(live[0], Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PurgeAll_RunStopsInTheFirstRecord_NothingElseTouched()
    {
        var (_, first) = Items((QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.InQuarantine));
        var (_, second) = Items((QuarantineItemKind.File, @"C:\B\1.txt", QuarantineItemState.InQuarantine));
        AddRecord("Alpha", T0, items: first);
        AddRecord("Beta", T0.AddMinutes(-1), items: second);
        await Vm.LoadAsync();
        _rig.Store.PurgeItemAsync(first[0], Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new QuarantinePurgeItemResult(QuarantinePurgeStatus.JournalFailed));
        _rig.Dialogs.Answer = d => d.Buttons.FirstOrDefault(b => b.IsDanger) ?? d.Buttons.First(b => b.IsCancel);

        await Vm.PurgeAllCommand.ExecuteAsync(null);

        await _rig.Store.DidNotReceive().PurgeItemAsync(second[0], Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _rig.Store.DidNotReceive().RemoveFinishedRecordAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Purge_RunStops_OnJournalFailure_NoFurtherItems()
    {
        var (op, items) = Items(
            (QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.InQuarantine),
            (QuarantineItemKind.File, @"C:\A\2.txt", QuarantineItemState.InQuarantine));
        var record = AddRecord("Alpha", T0, items: items);
        await Select(record);
        _rig.Store.PurgeItemAsync(items[0], Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new QuarantinePurgeItemResult(QuarantinePurgeStatus.JournalFailed));
        _rig.Dialogs.Answer = d => d.Buttons.FirstOrDefault(b => b.IsDanger) ?? d.Buttons.First(b => b.IsCancel);

        await Vm.PurgeCommand.ExecuteAsync(null);

        await _rig.Store.DidNotReceive().PurgeItemAsync(items[1], Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _rig.Store.DidNotReceive().RemoveFinishedRecordAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    // ---- AC-13 ----

    [Fact]
    public async Task OneActionAtATime_SecondRunNotPossible_AC13()
    {
        var (op, items) = Items((QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.InQuarantine));
        var record = AddRecord("Alpha", T0, items: items);
        await Select(record);
        var gate = new TaskCompletionSource<RestoreSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        _rig.Restore.RestoreAsync(default!, default, Ct).ReturnsForAnyArgs(_ => gate.Task);

        var run = Vm.RestoreCommand.ExecuteAsync(null);

        Assert.True(Vm.IsBusy);
        Assert.False(Vm.RestoreCommand.CanExecute(null));
        Assert.False(Vm.PurgeCommand.CanExecute(null));
        Vm.RestoreCommand.Execute(null);
        gate.SetResult(Summary((items[0], new(RestoreStatus.Restored))));
        await run;
        await _rig.Restore.Received(1).RestoreAsync(Arg.Any<RestoreRequest>(), Arg.Any<IProgress<RestoreProgress>>(), Arg.Any<CancellationToken>());
        Assert.False(Vm.IsBusy);
    }

    // ---- a record whose removal has just finished (BUG-041-01) ----

    [Fact]
    public async Task FinishedRemoval_PurgeAndRestoreAreAvailableAtOnce_BUG_041_01()
    {
        var (_, items) = Items((QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.InQuarantine));
        var record = AddRecord("Alpha", T0, items: items);
        await Select(record);

        Assert.True(Vm.RestoreCommand.CanExecute(null));
        Assert.True(Vm.PurgeCommand.CanExecute(null));
        Assert.True(Vm.CanPurgeAll);
        Assert.Null(Vm.DisabledExplanation);
    }

    // ---- closing the window (FR-10) ----

    [Fact]
    public async Task WindowClosesDuringRestore_ActionCancelled_NoResultDialogAppears_FR10()
    {
        var (op, items) = Items((QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.InQuarantine));
        var record = AddRecord("Alpha", T0, items: items);
        await Select(record);
        CancellationToken seen = default;
        _rig.Restore.RestoreAsync(default!, default, Ct).ReturnsForAnyArgs(async call =>
        {
            seen = call.Arg<CancellationToken>();
            try
            {
                await Task.Delay(Timeout.Infinite, seen);
            }
            catch (OperationCanceledException)
            {
            }

            return new RestoreSummary([], new Dictionary<RestoreStatus, int>(), true);
        });
        var guard = (Uninstaller.App.Shell.IWindowCloseGuard)Vm;

        var run = Vm.RestoreCommand.ExecuteAsync(null);
        Assert.True(guard.NeedsConfirmation);
        var close = await guard.ConfirmCloseAsync();
        await run;

        Assert.True(close);
        Assert.True(seen.IsCancellationRequested);
        Assert.Empty(_rig.Dialogs.Shown);
    }

    // ---- remove from the list (FR-9, P-94) ----

    [Fact]
    public async Task RemoveRecord_OnlyForRestoredRows_ConfirmedThroughStore()
    {
        var done = Items((QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.Restored));
        var alive = Items((QuarantineItemKind.File, @"C:\B\1.txt", QuarantineItemState.InQuarantine));
        var doneRecord = AddRecord("Done", T0, items: done.Items);
        var aliveRecord = AddRecord("Alive", T0.AddDays(-1), items: alive.Items);
        _rig.Store.DismissRestoredAsync(done.Op, Arg.Any<CancellationToken>()).Returns(true);

        await Select(aliveRecord);
        Assert.False(Vm.CanRemoveRecord);
        Vm.SelectedRow = Vm.Rows.Single(r => r.Record.OperationId == doneRecord.OperationId);
        Assert.True(Vm.CanRemoveRecord);
        _rig.Dialogs.Answer = Confirmed;

        await Vm.RemoveRecordCommand.ExecuteAsync(null);

        await _rig.Store.Received(1).DismissRestoredAsync(done.Op, Arg.Any<CancellationToken>());
        await _rig.Store.DidNotReceiveWithAnyArgs().RemoveFinishedRecordAsync(default, Ct);
    }

    // ---- two blocks and "remove again" (P-94) ----

    [Fact]
    public async Task P94_EachBlockShowsItsOwnItems_ErasedOnesNowhere_NoZeroSize()
    {
        var op = Guid.NewGuid();
        var mixed = AddRecord("Mixed", T0, items:
        [
            Item(op, 1, QuarantineItemKind.File, @"C:\A\held.txt"),
            Item(op, 2, QuarantineItemKind.RegistryKey, @"HKCU\Software\A", QuarantineItemState.Restored, size: 0),
            Item(op, 3, QuarantineItemKind.File, @"C:\A\gone.txt", QuarantineItemState.Purged),
            Item(op, 4, QuarantineItemKind.File, @"C:\A\hidden.txt", QuarantineItemState.Dismissed),
        ]);
        var erased = Items((QuarantineItemKind.File, @"C:\B\1.txt", QuarantineItemState.Purged),
            (QuarantineItemKind.File, @"C:\B\2.txt", QuarantineItemState.DeletedPermanently));
        AddRecord("Erased", T0, items: erased.Items);

        await Vm.LoadAsync();

        Assert.Equal([(mixed.OperationId, false), (mixed.OperationId, true)], Vm.Rows.Select(r => (r.Record.OperationId, r.IsRestored)));
        Assert.Equal([typeof(QuarantineHeldHeading), typeof(QuarantineRecordRow), typeof(QuarantineRestoredHeading), typeof(QuarantineRecordRow)],
            Vm.Entries.Select(e => e.GetType()));
        Assert.Equal("", Vm.Rows[1].SizeText);

        Vm.SelectedRow = Vm.Rows[0];
        Assert.Equal(1, Assert.Single(Vm.ItemRows).Item.Number);
        Assert.True(Vm.CanRestore);
        Assert.False(Vm.CanRequarantine);
        Assert.False(Vm.CanRemoveRecord);

        Vm.SelectedRow = Vm.Rows[1];
        Assert.Equal(2, Assert.Single(Vm.ItemRows).Item.Number);
        Assert.False(Vm.CanRestore);
        Assert.False(Vm.CanPurge);
        Assert.True(Vm.CanRequarantine);
        Assert.True(Vm.CanRemoveRecord);
        Assert.DoesNotContain(Vm.Metrics, m => m.Key == _rig.L["Quarantine.Metric.Size"]);
    }

    [Fact]
    public async Task P94_FailedWithoutAFile_LeavesNoDeadRowAmongTheHeld()
    {
        var (_, items) = Items((QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.Restored),
            (QuarantineItemKind.File, @"C:\A\2.txt", QuarantineItemState.Failed));
        AddRecord("Alpha", T0, items: items);
        _rig.Store.IsSlotAbsentAsync(items[1], Arg.Any<CancellationToken>()).Returns(true);

        await Vm.LoadAsync();

        Assert.True(Assert.Single(Vm.Rows).IsRestored);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task P94_RemoveAgain_AsksFirst_SendsTheMarkedOrAll(bool markOne)
    {
        var (op, items) = Items((QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.Restored),
            (QuarantineItemKind.File, @"C:\A\2.txt", QuarantineItemState.Restored));
        await Select(AddRecord("Alpha", T0, items: items));
        RequarantineRequest? sent = null;
        _rig.Requarantine.RunAsync(default!, default, Ct).ReturnsForAnyArgs(c =>
        {
            sent = c.Arg<RequarantineRequest>();
            return new RequarantineSummary([.. sent.Selection!.Select(id => new RequarantineItemResult(id, RemovalStatus.Quarantined))], false);
        });
        await Vm.RequarantineCommand.ExecuteAsync(null); // the dialog is closed with the cross
        Assert.Null(sent);
        if (markOne)
        {
            Vm.ItemRows[1].IsChecked = true; // the list was read again after the action
        }

        _rig.Dialogs.Answer = Confirmed;
        await Vm.RequarantineCommand.ExecuteAsync(null);

        Assert.Equal(op, sent!.OperationId);
        Assert.Equal(markOne ? [Id(items[1])] : [Id(items[0]), Id(items[1])], sent.Selection!);
        Assert.NotNull(_rig.Notices.Toast);
    }

    [Fact]
    public async Task P94_RemoveAgain_WhatWasLeft_IsSaidWithTheReason()
    {
        var (_, items) = Items((QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.Restored));
        await Select(AddRecord("Alpha", T0, items: items));
        _rig.Requarantine.RunAsync(default!, default, Ct).ReturnsForAnyArgs(
            new RequarantineSummary([new(Id(items[0]), RemovalStatus.Skipped, "ObjectChanged")], false));
        _rig.Dialogs.Answer = d => d is ConfirmDialogViewModel ? Confirmed(d) : null;

        await Vm.RequarantineCommand.ExecuteAsync(null);

        var result = Assert.IsType<QuarantineResultDialogViewModel>(_rig.Dialogs.Shown[^1]);
        Assert.Equal(ReasonTexts.Of(_rig.L, "ObjectChanged"), Assert.Single(result.Details).Explanation);
        Assert.Null(_rig.Notices.Toast);
    }

    // ---- errors are shown, never swallowed ----

    [Fact]
    public async Task Load_StoreFails_ShowsTheError_RetryLoadsTheList()
    {
        _rig.Store.EnumerateAsync(Arg.Any<CancellationToken>()).Returns(
            _ => Task.FromException<IReadOnlyList<QuarantineRecord>>(new IOException("the disk is gone")),
            _ => Task.FromResult<IReadOnlyList<QuarantineRecord>>(_rig.Records));
        SimpleRecord("Alpha", T0);

        await Vm.LoadAsync();
        Assert.True(Vm.HasError);
        Assert.False(Vm.IsEmpty); // "nothing here" would be a lie

        Vm.RetryCommand.Execute(null);
        Assert.False(Vm.HasError);
        Assert.Single(Vm.Rows);
    }

    [Fact]
    public async Task ActionFails_SaysSo_AndTheNextOneIsPossible()
    {
        var (_, items) = Items((QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.InQuarantine));
        await Select(AddRecord("Alpha", T0, items: items));
        _rig.Restore.RestoreAsync(default!, default, Ct).ReturnsForAnyArgs<RestoreSummary>(_ => throw new IOException("the disk is gone"));

        await Vm.RestoreCommand.ExecuteAsync(null);

        Assert.Equal(_rig.L["Quarantine.ActionFailed"], _rig.Dialogs.Shown.Single().Message);
        Assert.False(Vm.IsBusy);
        Assert.True(Vm.RestoreCommand.CanExecute(null));
    }

    [Fact]
    public async Task Restore_RecordCouldNotBeUpdated_IsSaid_AndThereIsNoToast()
    {
        var (_, items) = Items((QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.InQuarantine));
        await Select(AddRecord("Alpha", T0, items: items));
        _rig.Restore.RestoreAsync(default!, default, Ct).ReturnsForAnyArgs(Summary((items[0], new(RestoreStatus.Restored))) with { RecordError = "JournalFailed" });

        await Vm.RestoreCommand.ExecuteAsync(null);

        Assert.EndsWith(ReasonTexts.Of(_rig.L, "JournalFailed"), _rig.Dialogs.Shown.Single().Message, StringComparison.Ordinal);
        Assert.Null(_rig.Notices.Toast);
    }

    [Fact]
    public async Task RemoveRecord_Refused_IsSaid()
    {
        var (op, items) = Items((QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.Restored));
        await Select(AddRecord("Done", T0, items: items));
        _rig.Store.DismissRestoredAsync(op, Arg.Any<CancellationToken>()).Returns(false);
        _rig.Dialogs.Answer = Confirmed;

        await Vm.RemoveRecordCommand.ExecuteAsync(null);

        Assert.Equal(_rig.L["Quarantine.RemoveRecord.Failed"], _rig.Dialogs.Shown[^1].Message);
    }

    [Fact]
    public async Task Purge_SendsTheWholeRecordInOneCall_BUG04301()
    {
        var (_, items) = Items(
            (QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.InQuarantine),
            (QuarantineItemKind.File, @"C:\A\2.txt", QuarantineItemState.InQuarantine),
            (QuarantineItemKind.File, @"C:\A\3.txt", QuarantineItemState.InQuarantine));
        await Select(AddRecord("Alpha", T0, items: items));
        _rig.Dialogs.Answer = Confirmed;

        await Vm.PurgeAllCommand.ExecuteAsync(null);

        await _rig.Store.Received(1).PurgeItemsAsync(Arg.Is<IReadOnlyList<QuarantineItem>>(l => l.Count == 3), QuarantinePurgeReasons.Manual,
            Arg.Any<Func<QuarantineItem, bool>>(), Arg.Any<Action<QuarantineItem, QuarantinePurgeItemResult>>(), Arg.Any<CancellationToken>());
    }

    // ---- erasing is stopped between items: what was erased stays erased, nothing more is touched ----

    /// <param name="throws">The store gives up in the middle of the second item; otherwise it finishes the item and the loop stops before the next one.</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Purge_CancelledBetweenItems_TouchesNothingMore_AndSaysSo(bool all, bool throws)
    {
        var (op, items) = Items(
            (QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.InQuarantine),
            (QuarantineItemKind.File, @"C:\A\2.txt", QuarantineItemState.InQuarantine),
            (QuarantineItemKind.File, @"C:\A\3.txt", QuarantineItemState.InQuarantine));
        var (otherOp, other) = Items((QuarantineItemKind.File, @"C:\B\1.txt", QuarantineItemState.InQuarantine));
        var record = AddRecord("Alpha", T0, items: items);
        AddRecord("Beta", T0.AddMinutes(-1), items: other);
        await Select(record);
        _rig.Dialogs.Answer = Confirmed;
        _rig.Store.PurgeItemAsync(items[1], Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            Vm.CancelCommand.Execute(null);
            return throws
                ? Task.FromCanceled<QuarantinePurgeItemResult>(call.Arg<CancellationToken>())
                : Task.FromResult(new QuarantinePurgeItemResult(QuarantinePurgeStatus.Purged, 1));
        });

        await (all ? Vm.PurgeAllCommand : Vm.PurgeCommand).ExecuteAsync(null);

        await _rig.Store.DidNotReceive().PurgeItemAsync(items[2], Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _rig.Store.DidNotReceive().PurgeItemAsync(other[0], Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _rig.Store.Received(1).RemoveFinishedRecordAsync(op, CancellationToken.None); // the store decides whether anything is left in it
        await _rig.Store.DidNotReceive().RemoveFinishedRecordAsync(otherOp, Arg.Any<CancellationToken>());
        var result = _rig.Dialogs.Shown[^1];
        Assert.StartsWith(_rig.L["Quarantine.Result.Cancelled"], result.Message, StringComparison.Ordinal);
        Assert.Contains(_rig.L.Format("Quarantine.Result.Counter", _rig.L.FormatEnum(QuarantinePurgeStatus.Purged), throws ? 1 : 2), result.Message, StringComparison.Ordinal);
        Assert.Null(_rig.Notices.Toast);
        Assert.False(Vm.IsBusy);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Purge_JournalStopsTheRun_IsSaid_AndTheRecordStays(bool all)
    {
        var (op, items) = Items(
            (QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.InQuarantine),
            (QuarantineItemKind.File, @"C:\A\2.txt", QuarantineItemState.InQuarantine),
            (QuarantineItemKind.File, @"C:\A\3.txt", QuarantineItemState.InQuarantine));
        await Select(AddRecord("Alpha", T0, items: items));
        _rig.Store.PurgeItemAsync(items[1], Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new QuarantinePurgeItemResult(QuarantinePurgeStatus.JournalFailed));
        _rig.Dialogs.Answer = Confirmed;

        await (all ? Vm.PurgeAllCommand : Vm.PurgeCommand).ExecuteAsync(null);

        await _rig.Store.DidNotReceive().PurgeItemAsync(items[2], Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _rig.Store.DidNotReceive().RemoveFinishedRecordAsync(op, Arg.Any<CancellationToken>()); // the first item is erased, but the record cannot be trusted now
        Assert.EndsWith(_rig.L["Quarantine.Result.PurgeStopped"], _rig.Dialogs.Shown[^1].Message, StringComparison.Ordinal);
        Assert.Null(_rig.Notices.Toast);
    }

    private static DialogButtonViewModel Confirmed(DialogViewModel d) => d.Buttons.FirstOrDefault(b => b.IsDanger) ?? d.Buttons.FirstOrDefault(b => !b.IsCancel) ?? d.Buttons[^1];

    // ---- AC-14 ----

    [Theory]
    [InlineData(AppLanguage.Ru)]
    [InlineData(AppLanguage.En)]
    public async Task Texts_NoPlaceholderKeys_BothLanguages_AC14(AppLanguage language)
    {
        var rig = new QuarantineRig(language);
        var l = rig.L;
        var (op, items) = Items(
            (QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.PendingReboot),
            (QuarantineItemKind.RegistryKey, @"HKCU\Software\A", QuarantineItemState.PartiallyDeleted));
        rig.Records.Add(Record(op, "Alpha", T0, QuarantineRecordFlags.Untrusted | QuarantineRecordFlags.Damaged, items));
        await rig.Vm.LoadAsync();
        rig.Vm.SelectedRow = rig.Vm.Rows[0];

        var texts = new List<string?> { rig.Vm.Title, rig.Vm.DisabledExplanation, rig.Vm.SelectedRow!.ItemsText, rig.Vm.SelectedRow.BlockText };
        texts.AddRange(rig.Vm.SelectedRow.Badges);
        texts.AddRange(rig.Vm.Metrics.SelectMany(m => new[] { m.Key, m.Value }));
        texts.AddRange(rig.Vm.ItemRows.SelectMany(r => new[] { r.KindText, r.StateText, r.DisabledText, r.DetailsText }));
        texts.AddRange(Enum.GetValues<RestoreStatus>().Select(v => l.FormatEnum(v)));
        texts.AddRange(Enum.GetValues<QuarantinePurgeStatus>().Select(v => l.FormatEnum(v)));
        texts.AddRange(Enum.GetValues<QuarantineItemKind>().Select(v => l.FormatEnum(v)));
        texts.AddRange(new[] { "PathExists", "IndexUnavailable", "KeyExists", "OperationInUse" }.Select(c => ReasonTextsProbe(l, c)));

        Assert.All(texts.Where(t => t is not null), t => Assert.False(t!.StartsWith('[') && t.EndsWith(']'), t));
    }

    private static string ReasonTextsProbe(Uninstaller.App.Localization.ILocalizer l, string code) => l["Quarantine.Reason." + code];
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BUG07701_FromASummary_OnlyTheRecordsOfThatRunAreErased_AfterTheQuestion(bool confirmed)
    {
        var (op, own) = Items((QuarantineItemKind.File, @"C:\A\1.txt", QuarantineItemState.InQuarantine));
        var (_, other) = Items((QuarantineItemKind.File, @"C:\B\1.txt", QuarantineItemState.InQuarantine));
        AddRecord("Beta", T0.AddMinutes(1), items: other);
        AddRecord("Alpha", T0, items: own);
        _rig.Dialogs.Answer = d => confirmed ? d.Buttons.FirstOrDefault(b => b.IsDanger) ?? d.Buttons.First(b => b.IsCancel)
            : d.Buttons.First(b => b.IsCancel);

        await Vm.ShowRecordsAsync(new QuarantineRequest([op], Erase: true));

        Assert.Equal(op, Vm.SelectedRow!.Record.OperationId);
        await _rig.Store.Received(confirmed ? 1 : 0).PurgeItemAsync(own[0], QuarantinePurgeReasons.Manual, Arg.Any<CancellationToken>());
        await _rig.Store.DidNotReceive().PurgeItemAsync(other[0], Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
}
