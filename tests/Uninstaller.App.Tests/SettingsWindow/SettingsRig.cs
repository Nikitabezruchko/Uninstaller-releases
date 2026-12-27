using NSubstitute;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.App.SettingsWindow;
using Uninstaller.App.Tests.Screens.Programs;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Settings;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.App.Tests.SettingsWindow;

/// <summary>Answers dialogs through a test script: the handler acts on the dialog (presses buttons); nothing real is shown (S-17).</summary>
internal sealed class ScriptedDialogs : IDialogService
{
    public List<DialogViewModel> Shown { get; } = [];

    public Func<DialogViewModel, Task> Handler { get; set; } = d =>
    {
        d.Cancel();
        return Task.CompletedTask;
    };

    public async Task<TResult?> ShowAsync<TResult>(DialogViewModel<TResult> dialog, CancellationToken cancellationToken = default)
        where TResult : class
    {
        Shown.Add(dialog);
        await Handler(dialog);
        return await dialog.Result;
    }

    public bool IsShowing => false;

    public void CancelAll()
    {
    }
}

internal sealed class FakeOperations : IOperationActivity
{
    public bool IsOperationRunning { get; set; }
}

internal sealed class FakePicker : IFolderPicker
{
    public string? Answer { get; set; }

    public string? PickFolder(string? initialFolder) => Answer;
}

/// <summary>The settings window on fakes: store, guard, file system, dialogs (S-17: no real folder is touched).</summary>
internal sealed class SettingsRig
{
    public const string Folder = @"C:\$UninstallerQuarantine";

    public SettingsRig(AppSettings? settings = null, AppLanguage language = AppLanguage.En)
    {
        L = ProgramTestData.Localizer(language);
        Current = settings ?? new AppSettings { QuarantineFolder = Folder };
        Store.Current.Returns(_ => Current);
        Store.UpdateAsync(Arg.Any<Func<AppSettings, AppSettings>>(), Arg.Any<CancellationToken>())
            .Returns(call => UpdateAsync(call.Arg<Func<AppSettings, AppSettings>>()));
        Guard.ValidateQuarantineFolder(Arg.Any<string>()).Returns(call =>
        {
            Calls.Add("guard");
            GuardThreads.Enqueue(Environment.CurrentManagedThreadId);
            GuardGate?.Wait();
            return GuardAnswer(call.Arg<string>());
        });
        System.FileSystem.AddDirectory(@"C:\Parent");
        Checker = new QuarantineFolderChecker(Guard, System.FileSystem, L);
        Saver = new SettingsSaver(Store, Operations, L);
        Service = new SettingsWindowService(Dialogs, NewForm, L);
    }

    /// <summary>Like the real store: the change is applied to the current snapshot, which moves only on success.</summary>
    private async Task<SettingsSaveResult> UpdateAsync(Func<AppSettings, AppSettings> change)
    {
        if (SaveGate is { } gate)
        {
            await gate.Task.ConfigureAwait(false); // the real store never needs the caller's thread
        }

        Calls.Add("save");
        var candidate = change(Current);
        Saved.Add(candidate);
        var result = SaveResults.Count > 0 ? SaveResults.Dequeue() : SaveResult;
        if (result == SettingsSaveResult.Saved)
        {
            Current = candidate;
        }

        return result;
    }
    public ILocalizer L { get; }

    public AppSettings Current { get; set; }

    public ISettingsStore Store { get; } = Substitute.For<ISettingsStore>();

    public ISafetyGuard Guard { get; } = Substitute.For<ISafetyGuard>();

    public FakeSystem System { get; } = FakeSystem.CreateDefault();

    public FakeOperations Operations { get; } = new();

    public FakePicker Picker { get; } = new();

    public ScriptedDialogs Dialogs { get; } = new();

    public QuarantineFolderChecker Checker { get; }

    public SettingsSaver Saver { get; }

    public SettingsWindowService Service { get; }

    /// <summary>The order of "guard" and "save" calls.</summary>
    public List<string> Calls { get; } = [];

    public List<AppSettings> Saved { get; } = [];

    public System.Collections.Concurrent.ConcurrentQueue<int> GuardThreads { get; } = new();

    public SettingsSaveResult SaveResult { get; set; } = SettingsSaveResult.Saved;

    /// <summary>Results of the next writes, before <see cref="SaveResult"/>.</summary>
    public Queue<SettingsSaveResult> SaveResults { get; } = new();

    /// <summary>Holds every write until completed.</summary>
    public TaskCompletionSource? SaveGate { get; set; }

    public ManualResetEventSlim? GuardGate { get; set; }

    public Func<string, SafetyVerdict> GuardAnswer { get; set; } = _ => new SafetyVerdict { IsAllowed = true };

    public SettingsFormViewModel NewForm() => new(Store, L, Operations, Picker, System.Environment, Saver, Checker);

    public SettingsDialogViewModel NewDialog(SettingsFormViewModel? form = null) => new(form ?? NewForm(), L);

    public static SafetyVerdict Reject(SafetyReason reason) =>
        new() { IsAllowed = false, Rule = SafetyRuleId.S03, Reason = reason };
}
