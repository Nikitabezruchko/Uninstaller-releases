using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using System.Text;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Tests.Quarantine;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Removal.RemovalFixture;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>F-053 (ADR-014): a busy file is asked to move into its quarantine slot at the next boot. Fakes only (S-17): no real request, no real queue.</summary>
public sealed class PendingRebootTests
{
    private const string Busy = App + @"\busy.dll";
    private readonly RemovalFixture _f = new();
    private readonly FakePendingFileRenames _renames;
    private readonly PendingRenameQueue _queue;

    public PendingRebootTests()
    {
        _renames = new FakePendingFileRenames(_f.Registry);
        _queue = new PendingRenameQueue(_f.Registry);
        _f.World.Rules.Add(new PendingRebootReconcileRule(_renames, _queue, _f.World.System.Environment));
    }

    private PendingRebootQuarantine Pending => new(_renames, _queue, _f.Fs, _f.World.System.Environment);

    private RemovalExecutor Executor() => new(_f.Fs, _f.Registry, _f.World.System.Environment, _f.Normalizer, _f.Guard, _f.World.CreateStore(),
        _f.World.Journal, [new FileRemovalHandler()], new ListLogger<RemovalExecutor>(), Pending);

    private Task<RemovalSummary> Run(params Finding[] items) => Executor().ExecuteAsync(new(_f.Targets, [.. items]), _f.Index, cancellationToken: Ct);

    private RemovalFixture AddBusy(string path = Busy, bool trusted = true)
    {
        _f.Fs.AddFile(path, "locked").MarkBusy(path);
        if (trusted)
        {
            Trust(path);
        }

        return _f;
    }

    // S-13/S-14: the parents are changeable by administrators only (the default fake directory is open to the user).
    private void Trust(string path)
    {
        for (var dir = Path.GetDirectoryName(path); dir is { Length: > 3 }; dir = Path.GetDirectoryName(dir))
        {
            _f.Fs.SetProtected(dir);
        }
    }

    private async Task<IReadOnlyList<QuarantineItem>> Items()
    {
        var records = await _f.World.CreateStore().EnumerateAsync(Ct);
        return [.. records.SelectMany(r => r.Parts).SelectMany(p => p.Items)];
    }

    private async Task<QuarantineItem> PendingItem(string source = Busy) =>
        (await Items()).Last(i => i.Source == source && PendingMarker.IsMarked(i));

    private async Task<QuarantineItem> Reconciled(string source = Busy)
    {
        await _f.World.CreateStore().ReconcileAsync();
        return await PendingItem(source);
    }

    private string Slot(QuarantineItem item) => QuarantineLayout.Join(QuarantineLayout.RecordFolderOf(item.ManifestPath), item.Slot!);

    private byte[] Manifest(QuarantineItem item) => _f.Fs.ReadAllBytes(item.ManifestPath);

    private async Task<QuarantineItem> Scheduled(string source = Busy)
    {
        AddBusy(source);
        var result = await Run(_f.File(source));
        Assert.Equal(RemovalStatus.PendingReboot, Assert.Single(result.Items).Status);
        return await PendingItem(source);
    }

    // ---- P-77: the file quarantine switched off ----

    private async Task<RemovalSummary> RunOff(params Finding[] items)
    {
        System.Collections.Immutable.ImmutableArray<Finding> selected = [.. items];
        var consent = PermanentDeleteGate.TryConsent(selected, PermanentDeleteGate.Assess(selected, 5, quarantineDisabled: true), true,
            PermanentDeleteGate.CaptureIdentities(selected, _f.Fs, withFolders: true))!;
        return await Executor().ExecuteAsync(new(_f.Targets, selected, QuarantineMode.PermanentByUserChoice) { Consent = consent }, _f.Index,
            cancellationToken: Ct);
    }

    [Fact]
    public async Task P77_BusyFile_IsErasedByTheStartAfterTheReboot()
    {
        AddBusy();
        var result = await RunOff(_f.File(Busy));
        Assert.Equal((RemovalStatus.PendingReboot, 1, 0),
            (Assert.Single(result.Items).Status, result.ErasedAfterReboot, result.KeptInQuarantine));
        var item = await PendingItem();

        Assert.Equal(0, (await _f.World.CreateStore().PurgeAfterRebootAsync(Ct)).ItemsPurged); // a start without a reboot
        _f.Fs.ReleaseBusy(Busy);
        _renames.SimulateReboot(_f.Fs);
        Assert.Equal(1, (await _f.World.CreateStore().PurgeAfterRebootAsync(Ct)).ItemsPurged);

        Assert.False(_f.Fs.Exists(Slot(item)));
        Assert.DoesNotContain(await Items(), i => i.State == QuarantineItemState.InQuarantine);
    }

    [Fact]
    public async Task WaitingRestore_StopsTheAfterRebootPurgeBeforeNextItem()
    {
        const string Other = App + @"\other.dll";
        AddBusy();
        AddBusy(Other);
        await RunOff(_f.File(Busy), _f.File(Other));
        var first = await PendingItem();
        var second = await PendingItem(Other);
        _f.Fs.ReleaseBusy(Busy);
        _f.Fs.ReleaseBusy(Other);
        _renames.SimulateReboot(_f.Fs);
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var journal = Substitute.For<IJournal>();
        journal.WriteAsync(Arg.Any<JournalEntry>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            if (((JournalEntry)call[0]).Kind == JournalActionKind.PurgedFromQuarantine)
            {
                entered.TrySetResult();
                await release.Task;
            }

            return JournalWriteResult.Success;
        });
        var world = _f.World;
        var store = new QuarantineStore(world.Fs, world.System.Registry, world.System.Environment, world.Settings, world.Guard, journal, world.Clock, world.Rules, NullLogger<QuarantineStore>.Instance);

        var purge = Task.Run(() => store.PurgeAfterRebootAsync(Ct), Ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var restore = store.BeginRestoreAsync(first.OperationId, Ct);
        await Task.Delay(100, Ct);
        release.SetResult();
        var report = await purge;
        using var scope = await restore.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(1, report.ItemsPurged);
        Assert.Single(new[] { first, second }, i => _f.Fs.Exists(Slot(i)));
    }

    [Fact]
    public async Task P77_AfterReboot_WithoutTheMark_OrWithAnotherFileInTheSlot_NothingIsErased()
    {
        const string Other = App + @"\other.dll";
        var unmarked = await Scheduled(Other); // an ordinary removal
        AddBusy();
        await RunOff(_f.File(Busy));
        var marked = await PendingItem();
        _f.Fs.ReleaseBusy(Busy);
        _f.Fs.ReleaseBusy(Other);
        _renames.SimulateReboot(_f.Fs);
        await _f.World.CreateStore().ReconcileAsync();
        _f.Fs.DeleteFile(Slot(marked));
        _f.Fs.AddFile(Slot(marked), "another");

        Assert.Equal(0, (await _f.World.CreateStore().PurgeAfterRebootAsync(Ct)).ItemsPurged);

        Assert.True(_f.Fs.Exists(Slot(marked)));
        Assert.True(_f.Fs.Exists(Slot(unmarked)));
    }

    [Theory]
    [InlineData("a longer file of a reinstalled program", false)]
    [InlineData(null, true)]
    public async Task P77_FileRewrittenInPlaceBeforeTheReboot_IsNotErased(string? content, bool onlyTheTime)
    {
        AddBusy();
        await RunOff(_f.File(Busy));
        var item = await PendingItem();
        var identity = _f.Fs.GetQuarantineSourceIdentity(Busy);
        _f.Fs.ReleaseBusy(Busy);
        var before = _f.Fs.GetEntry(Busy)!;
        if (onlyTheTime)
        {
            _f.Fs.SetTimes(Busy, before.CreationTimeUtc, before.LastWriteTimeUtc.AddMinutes(1));
        }
        else
        {
            _f.Fs.AddFile(Busy, content!);
        }

        Assert.Equal(identity, _f.Fs.GetQuarantineSourceIdentity(Busy));
        _renames.SimulateReboot(_f.Fs);

        Assert.Equal(0, (await _f.World.CreateStore().PurgeAfterRebootAsync(Ct)).ItemsPurged);
        Assert.True(_f.Fs.Exists(Slot(item)));
    }

    [Fact]
    public async Task P77_CancelledAfterTheFileWasQueued_ItStaysMarkedAndIsErasedAfterTheReboot()
    {
        const string Next = App + @"\zzz.txt";
        AddBusy();
        _f.Fs.AddFile(Next, "1");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        System.Collections.Immutable.ImmutableArray<Finding> selected = [_f.File(Busy), _f.File(Next)];
        var consent = PermanentDeleteGate.TryConsent(selected, PermanentDeleteGate.Assess(selected, 5, quarantineDisabled: true), true,
            PermanentDeleteGate.CaptureIdentities(selected, _f.Fs, withFolders: true))!;
        _renames.OnSchedule = (_, _) => cancel.Cancel();

        var result = await Executor().ExecuteAsync(new(_f.Targets, selected, QuarantineMode.PermanentByUserChoice) { Consent = consent },
            _f.Index, cancellationToken: cancel.Token);

        Assert.True(result.Cancelled);
        Assert.Equal(1, result.ErasedAfterReboot);
        Assert.True(_f.Fs.Exists(Next));
        _f.Fs.ReleaseBusy(Busy);
        _renames.SimulateReboot(_f.Fs);
        Assert.Equal(1, (await _f.World.CreateStore().PurgeAfterRebootAsync(Ct)).ItemsPurged);
    }

    [Fact]
    public async Task P77_FolderWithABusyFile_WhatWasErasedIsNotCountedAsInQuarantine()
    {
        _f.Fs.AddFile(App + @"\a.txt", "aaaa");
        AddBusy();

        var result = await RunOff(RemovalFixture.Whole(_f.File(App, true)));

        Assert.Equal(RemovalStatus.PendingReboot, Assert.Single(result.Items).Status);
        Assert.Equal((4L, 4L), (result.Total.MovedBytes, result.ErasedBytes));
        Assert.Equal(0, result.KeptInQuarantine);
    }

    // ---- AC-1 ----

    [Fact]
    public async Task AC1_FolderWithBusyFile_OthersMoved_BusyOneRequestAfterIntent_NothingElse()
    {
        _f.Fs.AddFile(App + @"\a.txt", "aaaa").AddFile(App + @"\b.txt", "bb");
        AddBusy();
        string[]? atRequest = null;
        _renames.OnSchedule = (_, _) => atRequest = _f.World.Lines(Assert.Single(_f.Fs.EnumerateRecursive(QuarantineWorld.CRoot), e => e.Path.EndsWith("manifest.jsonl", StringComparison.Ordinal)).Path);

        var item = Assert.Single((await Run(RemovalFixture.Whole(_f.File(App, true)))).Items);

        Assert.Equal(RemovalStatus.PendingReboot, item.Status);
        Assert.Equal((2, 1), (item.Moved, item.Remaining));
        Assert.Equal(6, item.MovedBytes); // the waiting file is not "moved" yet (F-060)
        var pending = await PendingItem();
        var call = Assert.Single(_renames.Calls);
        Assert.Equal((Busy, Slot(pending)), call);
        Assert.Equal(QuarantineItemState.PendingReboot, pending.State);
        Assert.True(_f.Fs.Exists(Busy));
        Assert.False(_f.Fs.Exists(App + @"\a.txt"));

        // The intent (with the marker) was already on disk, with no outcome, when the request was made.
        Assert.NotNull(atRequest);
        Assert.Contains(atRequest, l => l.Contains("\"pending\"", StringComparison.Ordinal) && l.Contains(@"busy.dll", StringComparison.Ordinal));
        Assert.DoesNotContain(atRequest, l => l.Contains("PendingReboot", StringComparison.Ordinal));
        Assert.Contains(_f.World.Journal.Entries, e => e.Kind == JournalActionKind.RemovalActionResult && e.Data["status"] == "PendingReboot");
    }

    [Fact]
    public async Task AC1_PendingItem_CannotBeRestored_AndSlotIsNotReused()
    {
        var pending = await Scheduled();
        var store = _f.World.CreateStore();
        using var restore = new RestoreExecutor(store, [new FileRemovalHandler()], _f.World.Journal,
            (targets, _) => Task.FromResult<ForeignInstallIndex?>(new(targets, 1, [], PathTrie.Build([]), [])));

        var restored = await restore.RestoreAsync(new(pending.OperationId), cancellationToken: Ct);

        var outcome = Assert.Single(restored.Items, i => i.Id.Number == pending.Number).Outcome;
        Assert.Equal(RestoreStatus.Unavailable, outcome.Status);
        Assert.False(_f.Fs.Exists(Slot(pending))); // nothing was moved into or out of the slot
        Assert.Single(_renames.Calls);
    }

    // ---- AC-2: no request ----

    [Fact]
    public async Task AC2_AccessDenied_IsNotALock_NoRequest()
    {
        AddBusy();
        _f.Fs.ReleaseBusy(Busy);
        _f.Fs.InjectFault(FakeFileSystemOperation.Move, Busy, IoErrorKind.AccessDenied);

        var item = Assert.Single((await Run(_f.File(Busy))).Items);

        Assert.Equal(RemovalStatus.Failed, item.Status);
        Assert.Empty(_renames.Calls);
        Assert.Empty(_renames.QueueStrings());
    }

    [Fact]
    public async Task AC2_OtherProgramsPath_NoRequest()
    {
        // S-05: the file lies in the folder of another installed program; the repeated recheck refuses before any request.
        using var catalog = new Uninstaller.Core.Tests.Anchors.AnchorWorld();
        catalog.Add("d", "Discord", App);
        _f.Targets = await catalog.CaptureAsync("d");
        catalog.Add("foo", "Other", App + @"\Foo");
        var index = await catalog.IndexAsync(_f.Targets);
        const string foreign = App + @"\Foo\x.dll";
        AddBusy(foreign);

        var result = await Executor().ExecuteAsync(new(_f.Targets, [_f.File(foreign)]), index, cancellationToken: Ct);
        var item = Assert.Single(result.Items);

        Assert.NotEqual(RemovalStatus.PendingReboot, item.Status);
        Assert.Empty(_renames.Calls);
    }

    [Fact]
    public async Task AC2_ReplacedFile_IdentityDiffers_NoRequest_ManifestNotWritten()
    {
        AddBusy();
        var finding = _f.File(Busy);
        var session = _f.World.CreateStore().OpenSession(QuarantineWorld.Info());
        var other = new FileObjectIdentity(1, 99, 1);

        var outcome = await Pending.TryScheduleAsync(new RemovalAction(finding, finding.Target, other, QuarantineItemKind.File, 6), session, Ct);

        Assert.Equal((RemovalStatus.Skipped, "ObjectChanged"), (outcome.Status, outcome.ReasonCode));
        Assert.Empty(_renames.Calls);
        Assert.False(_f.Fs.Exists(QuarantineWorld.CRoot + @"\" + session.OperationId.ToString("D")));
    }

    [Fact]
    public async Task AC2_LinkInThePath_NoRequest()
    {
        _f.Fs.AddFile(App + @"\sub\x.dll", "x").MarkBusy(App + @"\sub\x.dll");
        var finding = _f.File(App + @"\sub\x.dll");
        _f.Fs.AddDirectory(@"C:\elsewhere");
        _f.Fs.ReplaceWithJunction(App + @"\sub", @"C:\elsewhere");

        var item = Assert.Single((await Run(finding)).Items);

        Assert.NotEqual(RemovalStatus.PendingReboot, item.Status);
        Assert.Empty(_renames.Calls);
    }

    [Fact]
    public async Task AC2_UnsupportedVolume_NoRequest()
    {
        _f.World.System.Environment.AddVolume(@"E:\", VolumeKind.Removable, "NTFS");
        _f.Fs.AddDirectory(@"E:\");
        _f.Fs.AddFile(@"E:\app\x.dll", "x").MarkBusy(@"E:\app\x.dll");
        var finding = _f.File(@"E:\app\x.dll");
        var session = _f.World.CreateStore().OpenSession(QuarantineWorld.Info());
        var identity = _f.Fs.GetQuarantineSourceIdentity(@"E:\app\x.dll");

        var outcome = await Pending.TryScheduleAsync(new RemovalAction(finding, finding.Target, identity, QuarantineItemKind.File, 1), session, Ct);

        Assert.Equal(RemovalStatus.Skipped, outcome.Status);
        Assert.Empty(_renames.Calls);
    }

    [Fact]
    public async Task AC2_AlreadyInTheQueue_NoSecondRequest()
    {
        AddBusy();
        _renames.Queue(Busy, @"C:\elsewhere\x");

        var item = Assert.Single((await Run(_f.File(Busy))).Items);

        Assert.Equal(RemovalStatus.Skipped, item.Status);
        Assert.Equal("AlreadyQueued", item.ReasonCode);
        Assert.Empty(_renames.Calls);
    }

    [Fact]
    public async Task AC2_ManifestFailsBeforeTheRequest_NoRequest()
    {
        AddBusy();
        var finding = _f.File(Busy);
        var session = _f.World.CreateStore().OpenSession(QuarantineWorld.Info());
        _f.Fs.InjectFault(FakeFileSystemOperation.AppendLine, $@"{QuarantineWorld.CRoot}\{session.OperationId:D}\manifest.jsonl", IoErrorKind.DiskFull, times: 10);

        var outcome = await Pending.TryScheduleAsync(
            new RemovalAction(finding, finding.Target, _f.Fs.GetQuarantineSourceIdentity(Busy), QuarantineItemKind.File, 6), session, Ct);

        Assert.Equal(RemovalStatus.Failed, outcome.Status);
        Assert.True(outcome.StopOperation);
        Assert.Empty(_renames.Calls);
    }

    [Fact]
    public async Task AC2_WindowsRefuses_NoFalseWaiting_ManifestSaysFailed()
    {
        AddBusy();
        _renames.FailWith = IoErrorKind.AccessDenied;

        var item = Assert.Single((await Run(_f.File(Busy))).Items);

        Assert.Equal((RemovalStatus.Failed, QuarantineReasons.PendingScheduleFailed), (item.Status, item.ReasonCode));
        Assert.Single(_renames.Calls);
        Assert.Empty(_renames.QueueStrings());
        var written = await PendingItem();
        Assert.Equal(QuarantineItemState.Failed, written.State);
        Assert.Equal("PendingScheduleFailed.AccessDenied", written.ReasonCode);
    }

    [Fact]
    public async Task AC2_AcceptedButNotInTheQueue_IsUncertain_ItemStaysIncomplete_NoRetry()
    {
        AddBusy();
        _renames.SilentNoQueue = true;

        var item = Assert.Single((await Run(_f.File(Busy))).Items);
        await _f.World.CreateStore().ReconcileAsync();

        Assert.Equal("PendingUncertain", item.ReasonCode);
        Assert.Equal(QuarantineItemState.Incomplete, (await PendingItem()).State); // protected; no proof either way
        Assert.Single(_renames.Calls);
    }

    [Fact]
    public async Task AC2_RequestFailsButWasQueued_IsStillRecordedAsWaiting()
    {
        AddBusy();
        _renames.FailAfterQueueing = true;

        var item = Assert.Single((await Run(_f.File(Busy))).Items);

        Assert.Equal(RemovalStatus.PendingReboot, item.Status);
        Assert.Single(_renames.Calls);
    }

    [Fact]
    public async Task S11_ParentChangeableByTheUser_NoRequest_NoIntentWritten()
    {
        AddBusy(Busy, trusted: false);

        var item = Assert.Single((await Run(_f.File(Busy))).Items);

        Assert.NotEqual(RemovalStatus.PendingReboot, item.Status);
        Assert.Empty(_renames.Calls);
        Assert.DoesNotContain(await Items(), i => PendingMarker.IsMarked(i));
    }

    [Fact]
    public async Task S11_OnlyTheImmediateParentIsProtected_AGrandparentIsOpen_NoRequest()
    {
        AddBusy(Busy, trusted: false);
        _f.Fs.SetProtected(App);

        Assert.NotEqual(RemovalStatus.PendingReboot, Assert.Single((await Run(_f.File(Busy))).Items).Status);
        Assert.Empty(_renames.Calls);
    }

    [Fact]
    public async Task S11_SecurityOfAParentUnreadable_NoRequest()
    {
        AddBusy();
        _f.Fs.InjectFault(FakeFileSystemOperation.GetEntrySecurity, App, IoErrorKind.AccessDenied, times: 5);

        Assert.NotEqual(RemovalStatus.PendingReboot, Assert.Single((await Run(_f.File(Busy))).Items).Status);
        Assert.Empty(_renames.Calls);
    }

    [Fact]
    public async Task S11_ParentOwnedByAnotherUser_NoRequest()
    {
        AddBusy();
        _f.Fs.SetOwner(App, QuarantineWorld.UserSid);

        Assert.NotEqual(RemovalStatus.PendingReboot, Assert.Single((await Run(_f.File(Busy))).Items).Status);
        Assert.Empty(_renames.Calls);
    }

    [Fact]
    public async Task R23_ParentRightsChangeAfterThePlan_RecheckBeforeTheRequest_NoRequest_Failed()
    {
        AddBusy();
        var flipped = false;
        var busy = false;
        _f.Fs.OnOperation = (op, path) =>
        {
            if (op != FakeFileSystemOperation.GetEntrySecurity || busy || flipped || !path.Equals(App, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            busy = true;
            var planned = _f.Fs.EnumerateRecursive(QuarantineWorld.CRoot).Where(e => e.Path.EndsWith("manifest.jsonl", StringComparison.Ordinal))
                .Any(e => Encoding.UTF8.GetString(_f.Fs.ReadAllBytes(e.Path)).Contains("\"pending\"", StringComparison.Ordinal));
            busy = false;
            if (planned)
            {
                flipped = true;
                _f.Fs.SetOwner(App, QuarantineWorld.UserSid);
            }
        };

        var item = Assert.Single((await Run(_f.File(Busy))).Items);

        Assert.True(flipped);
        Assert.Empty(_renames.Calls);
        Assert.NotEqual(RemovalStatus.PendingReboot, item.Status);
        Assert.Equal(QuarantineItemState.Failed, (await PendingItem()).State);
        Assert.Equal("UntrustedPath", (await PendingItem()).ReasonCode);
    }

    [Fact]
    public async Task R16_RequestStage_HasItsOwnJournalRecord_BeforeTheResult()
    {
        AddBusy();

        await Run(_f.File(Busy));

        var entries = _f.World.Journal.Entries.Where(e => e.Kind is JournalActionKind.PendingRebootMove or JournalActionKind.RemovalActionResult).ToList();
        var stage = Assert.Single(entries, e => e.Kind == JournalActionKind.PendingRebootMove);
        Assert.Equal("schedule=accepted;queue=present", stage.Data["detail"]);
        Assert.Equal(Busy, stage.Target!.Path);
        Assert.True(entries.IndexOf(stage) < entries.FindLastIndex(e => e.Kind == JournalActionKind.RemovalActionResult));
    }

    [Fact]
    public async Task R17_AnyExceptionFromTheRequest_QueueIsReRead_NothingQueued_MeansFailedNotWaiting()
    {
        AddBusy();
        _renames.ThrowOther = new InvalidOperationException("boom");

        var item = Assert.Single((await Run(_f.File(Busy))).Items);

        Assert.Equal((RemovalStatus.Failed, QuarantineReasons.PendingScheduleFailed), (item.Status, item.ReasonCode));
        Assert.Equal(QuarantineItemState.Failed, (await PendingItem()).State);
    }

    [Fact]
    public async Task R14_OddQueue_EndToEnd_NoRequest_NoIntent()
    {
        AddBusy();
        _f.Registry.AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, PendingRenameQueue.Key);
        _f.Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, PendingRenameQueue.Key, PendingRenameQueue.ValueName,
            RegistryValue.MultiString(@"\??\C:\other"));

        var item = Assert.Single((await Run(_f.File(Busy))).Items);

        Assert.Equal("CheckFailed", item.ReasonCode);
        Assert.Empty(_renames.Calls);
        Assert.DoesNotContain(await Items(), i => PendingMarker.IsMarked(i));
    }

    // ---- AC-3: reconciliation ----

    [Fact]
    public async Task AC3_CrashAfterTheRequest_TwoStarts_ResolvedWithoutAnotherRequest()
    {
        AddBusy();
        var finding = _f.File(Busy);
        var session = _f.World.CreateStore().OpenSession(QuarantineWorld.Info());
        var manifest = $@"{QuarantineWorld.CRoot}\{session.OperationId:D}\manifest.jsonl";
        _renames.OnSchedule = (_, _) => _f.Fs.InjectFault(FakeFileSystemOperation.AppendLine, manifest, IoErrorKind.Other);

        var outcome = await Pending.TryScheduleAsync(
            new RemovalAction(finding, finding.Target, _f.Fs.GetQuarantineSourceIdentity(Busy), QuarantineItemKind.File, 6), session, Ct);
        Assert.Equal("ManifestWriteFailed", outcome.ReasonCode);
        Assert.Equal(QuarantineItemState.Incomplete, (await PendingItem()).State);

        // The built-in file rule would say "not moved" here; the marker keeps it away. The queue proves our request.
        Assert.Equal(QuarantineItemState.PendingReboot, (await Reconciled()).State);
        var after = await Reconciled();
        Assert.Equal(QuarantineItemState.PendingReboot, after.State);
        Assert.Single(_renames.Calls);

        _f.Fs.ReleaseBusy(Busy);
        _renames.SimulateReboot(_f.Fs);
        Assert.Equal(QuarantineItemState.InQuarantine, (await Reconciled()).State);
        Assert.Single(_renames.Calls);
    }

    [Fact]
    public async Task AC3_Waiting_QueueStillThere_ManifestUnchanged()
    {
        var item = await Scheduled();
        var before = Manifest(item);

        Assert.Equal(QuarantineItemState.PendingReboot, (await Reconciled()).State);

        Assert.Equal(before, Manifest(item));
    }

    [Fact]
    public async Task AC3_BootedAndOnlyInTheSlot_InQuarantine()
    {
        var item = await Scheduled();
        _f.Fs.ReleaseBusy(Busy);
        _renames.SimulateReboot(_f.Fs);

        Assert.Equal(QuarantineItemState.InQuarantine, (await Reconciled()).State);
        Assert.True(_f.Fs.Exists(Slot(item)));
        Assert.False(_f.Fs.Exists(Busy));
    }

    [Fact]
    public async Task AC3_BootedAndOnlyAtTheSource_NotMoved_NothingAnywhere_NotFound()
    {
        var item = await Scheduled();
        _renames.SimulateReboot(_f.Fs, applyQueue: false);
        var notMoved = await Reconciled();
        Assert.Equal((QuarantineItemState.Failed, QuarantineReasons.InterruptedNotMoved), (notMoved.State, notMoved.ReasonCode));

        var second = await Scheduled(App + @"\two.dll");
        _f.Fs.ReleaseBusy(App + @"\two.dll");
        _f.Fs.DeleteFile(App + @"\two.dll");
        _renames.SimulateReboot(_f.Fs, applyQueue: false);
        var notFound = await Reconciled(App + @"\two.dll");
        Assert.Equal((QuarantineItemState.Failed, QuarantineReasons.InterruptedNotFound), (notFound.State, notFound.ReasonCode));
        Assert.NotEqual(item.ManifestPath, second.ManifestPath);
    }

    [Fact]
    public async Task AC3_NoProofOfABoot_BothPaths_Replaced_ReadFails_ManifestUnchanged()
    {
        var item = await Scheduled();
        var before = Manifest(item);
        _renames.SimulateReboot(_f.Fs, applyQueue: false);
        _renames.BootTime -= TimeSpan.FromHours(3); // no later boot than the recorded one: the queue is empty, but nothing proves it ran
        Assert.Equal(QuarantineItemState.PendingReboot, (await Reconciled()).State);

        _renames.BootTime += TimeSpan.FromHours(3);
        _f.Fs.AddFile(Slot(item), "copy"); // both paths present
        Assert.Equal(QuarantineItemState.PendingReboot, (await Reconciled()).State);
        _f.Fs.DeleteFile(Slot(item));

        _f.Fs.ReleaseBusy(Busy);
        _f.Fs.DeleteFile(Busy);
        _f.Fs.AddFile(Slot(item), "someone else's file"); // a different object in the slot
        Assert.Equal(QuarantineItemState.PendingReboot, (await Reconciled()).State);
        _f.Fs.DeleteFile(Slot(item));
        _f.Fs.AddFile(Busy, "another object at the source");
        Assert.Equal(QuarantineItemState.PendingReboot, (await Reconciled()).State);

        _f.Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, PendingRenameQueue.Key, PendingRenameQueue.ValueName, RegistryValue.String("junk"));
        Assert.Equal(QuarantineItemState.PendingReboot, (await Reconciled()).State);
        Assert.Equal(before, Manifest(item));
        Assert.Single(_renames.Calls);
    }

    [Fact]
    public async Task AC3_BuiltInFileRule_DoesNotApplyToMarkedOrWaitingItems_RegressionForTheRest()
    {
        var item = await Scheduled();
        var rule = new FileSystemReconcileRule(_f.World.System.Environment);
        Assert.False(rule.AppliesTo(item with { State = QuarantineItemState.Incomplete }));
        Assert.False(rule.AppliesTo(item with { Data = new Dictionary<string, string>() })); // a waiting item, even if the marker were lost
        Assert.True(rule.AppliesTo(item with { Data = new Dictionary<string, string>(), State = QuarantineItemState.Incomplete }));
    }

    // ---- AC-4: restore interrupted ----

    [Fact]
    public async Task AC4_OriginalIsBack_NoSlot_NoRequest_Restored()
    {
        var item = await Scheduled();
        _f.Fs.ReleaseBusy(Busy);
        _renames.SimulateReboot(_f.Fs);
        Assert.Equal(QuarantineItemState.InQuarantine, (await Reconciled()).State);

        _f.Fs.Move(Slot(item), Busy); // a restore that stopped before writing "restored"

        var restored = await Reconciled();
        Assert.Equal(QuarantineItemState.Restored, restored.State);
        Assert.Single(_renames.Calls);
    }

    [Fact]
    public async Task AC4_NotProved_ManifestUnchanged()
    {
        var item = await Scheduled();
        _f.Fs.ReleaseBusy(Busy);
        _renames.SimulateReboot(_f.Fs);
        await Reconciled();
        var before = Manifest(item);

        // the slot is still there
        Assert.Equal(QuarantineItemState.InQuarantine, (await Reconciled()).State);

        // another object at the source, slot gone
        _f.Fs.DeleteFile(Slot(item));
        _f.Fs.AddFile(Busy, "a new file");
        Assert.Equal(QuarantineItemState.InQuarantine, (await Reconciled()).State);

        // the original is back, but the queue still names the path; and then the queue cannot be read
        _f.Fs.DeleteFile(Busy);
        _f.Fs.AddFile(Slot(item), "locked");
        Assert.Equal(before, Manifest(item));
        _renames.Queue(Busy, @"C:\other");
        Assert.Equal(QuarantineItemState.InQuarantine, (await Reconciled()).State);
        Assert.Equal(before, Manifest(item));
    }

    // ---- queue reading ----

    [Fact]
    public void Queue_ParsesNtPrefixAndReplaceFlag_AndNeverReportsAnUnreadableValueAsEmpty()
    {
        _renames.Queue(@"C:\a\x", @"C:\q\1");
        _renames.Queue(@"C:\a\del", null);
        var pairs = _queue.Read();
        Assert.Equal([new PendingRenamePair(@"C:\a\x", @"C:\q\1"), new PendingRenamePair(@"C:\a\del", null)], pairs);
        Assert.True(PendingRenameQueue.Contains(pairs, @"c:\A\X", @"C:\Q\1"));
        Assert.False(PendingRenameQueue.Contains(pairs, @"C:\a", @"C:\q\1")); // whole paths, not a prefix
        Assert.True(_queue.Mentions(@"C:\q\1"));

        var key = (RegistryHive.LocalMachine, RegistryView.Registry64, PendingRenameQueue.Key, PendingRenameQueue.ValueName);
        _f.Registry.AddValue(key.Item1, key.Item2, key.Item3, key.Item4, RegistryValue.MultiString(@"\??\C:\a", @"!\??\C:\b", @"\??\C:\odd"));
        Assert.Equal(IoErrorKind.Other, Assert.Throws<SystemIoException>(_queue.Read).Kind);
        _f.Registry.AddValue(key.Item1, key.Item2, key.Item3, key.Item4, RegistryValue.MultiString(@"\??\C:\a", @"!\??\C:\b"));
        Assert.Equal(new PendingRenamePair(@"C:\a", @"C:\b"), Assert.Single(_queue.Read()));
        Assert.Empty(new PendingRenameQueue(new FakeRegistry()).Read());
    }

    [Fact]
    public void Manifest_Marker_IsPlainDataInPlanned()
    {
        var marker = PendingMarker.Create(new DateTimeOffset(2026, 5, 1, 8, 0, 0, TimeSpan.Zero), new FileObjectIdentity(0xAB, 77, 1));
        var line = ManifestCodec.EncodePlanned(DateTimeOffset.UnixEpoch, 1, new QuarantinePlanRequest(QuarantineItemKind.File, Busy, QuarantineSlotKind.Files, 1) { Data = marker }, "0000000000000001", @"files\1");
        Assert.Contains("\"pending\"", line, StringComparison.Ordinal);
        Assert.Contains("00000000000000ab", line, StringComparison.Ordinal);
        Assert.Equal("1", marker["pending"]);
    }
}
