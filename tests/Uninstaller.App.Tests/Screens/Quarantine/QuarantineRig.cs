using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Quarantine;
using Uninstaller.App.Shell;
using Uninstaller.App.Tests.Screens.Programs;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Settings;

namespace Uninstaller.App.Tests.Screens.Quarantine;

/// <summary>Answers dialogs by choosing a button: the test says which one (null = the cross); nothing real is shown (S-17).</summary>
internal sealed class FakeDialogs : IDialogService
{
    public List<DialogViewModel> Shown { get; } = [];

    /// <summary>Picks the button to press for a dialog; null = cancel.</summary>
    public Func<DialogViewModel, DialogButtonViewModel?> Answer { get; set; } = d => d.Buttons.FirstOrDefault(b => b.IsCancel);

    public async Task<TResult?> ShowAsync<TResult>(DialogViewModel<TResult> dialog, CancellationToken cancellationToken = default)
        where TResult : class
    {
        Shown.Add(dialog);
        if (Answer(dialog) is { } button)
        {
            button.Command.Execute(null);
        }
        else
        {
            dialog.Cancel();
        }

        return await dialog.Result;
    }

    public bool IsShowing => false;

    public void CancelAll()
    {
    }
}

/// <summary>The quarantine screen on fakes: the store, the restore executor, the catalog and the dialogs (S-17: nothing is deleted).</summary>
internal sealed class QuarantineRig
{
    public QuarantineRig(AppLanguage language = AppLanguage.En)
    {
        L = ProgramTestData.Localizer(language);
        Store.ReconcileAsync().Returns(_ => Reconcile.Task);
        Store.EnumerateAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyList<QuarantineRecord>>(Records));
        Store.PurgeItemAsync(Arg.Any<QuarantineItem>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(c => new QuarantinePurgeItemResult(QuarantinePurgeStatus.Purged, c.Arg<QuarantineItem>().SizeBytes));
        // The batch call of the screen: the contract of the store (between two items "Stop" and StopsRun end it) over the per-item stub.
        Store.PurgeItemsAsync(default!, default!, default!, default!, default).ReturnsForAnyArgs(async c =>
        {
            var token = c.Arg<CancellationToken>();
            foreach (var item in c.Arg<IReadOnlyList<QuarantineItem>>())
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                QuarantinePurgeItemResult result;
                try
                {
                    result = await Store.PurgeItemAsync(item, c.Arg<string>(), token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }

                c.Arg<Action<QuarantineItem, QuarantinePurgeItemResult>>()(item, result);
                if (result.StopsRun)
                {
                    return;
                }
            }
        });
        Reconcile.SetResult(QuarantineReconcileReport.Empty);
        Vm = new QuarantineScreenViewModel(
            Store, Restore, Requarantine, Catalog, Dialogs, L, NullLogger<QuarantineScreenViewModel>.Instance,
            Notices);
    }

    public LocalizationService L { get; }

    public UiNotices Notices { get; } = new();

    public IQuarantineStore Store { get; } = Substitute.For<IQuarantineStore>();

    public IRestoreExecutor Restore { get; } =Substitute.For<IRestoreExecutor>();

    public IRequarantineExecutor Requarantine { get; } = Substitute.For<IRequarantineExecutor>();

    public ICatalogReload Catalog { get; } = Substitute.For<ICatalogReload>();

    public FakeDialogs Dialogs { get; } = new();

    public TaskCompletionSource<QuarantineReconcileReport> Reconcile { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public List<QuarantineRecord> Records { get; } = [];

    public QuarantineScreenViewModel Vm { get; }

    public static QuarantineRecord Record(
        Guid op, string name, DateTimeOffset started, QuarantineRecordFlags flags = QuarantineRecordFlags.None, params QuarantineItem[] items)
    {
        var program = new QuarantineProgram(name, "1.0", "Vendor", name.ToLowerInvariant());
        var header = new QuarantineHeader(op, new QuarantineSessionInfo(program, false, QuarantineMode.Quarantine), started, 1);
        var manifest = $@"C:\ProgramData\Q\{op:D}\manifest.jsonl";
        return new QuarantineRecord(op, header, [new QuarantinePart(@"C:\ProgramData\Q", manifest, flags, items)]);
    }

    public static QuarantineItem Item(
        Guid op, int number, QuarantineItemKind kind, string source, QuarantineItemState state = QuarantineItemState.InQuarantine,
        long size = 1000, string? reason = null) =>
        new(op, number, $@"C:\ProgramData\Q\{op:D}\manifest.jsonl", @"C:\ProgramData\Q", kind, kind.ToString(), source, null, "0000000000000001",
            0, size, null, new Dictionary<string, string> { ["hive"] = "HKCU", ["view"] = "64" }, state, reason);

    public static RestoreId Id(QuarantineItem item) => new(item.ManifestPath, item.Number);

    public static RestoreSummary Summary(params (QuarantineItem Item, RestoreOutcome Outcome)[] results) =>
        new([.. results.Select(r => new RestoreItemResult(Id(r.Item), r.Outcome))],
            results.GroupBy(r => r.Outcome.Status).ToDictionary(g => g.Key, g => g.Count()), false);

    public DialogButtonViewModel? Button(DialogViewModel dialog, string label) => dialog.Buttons.FirstOrDefault(b => b.Label == label);
}
