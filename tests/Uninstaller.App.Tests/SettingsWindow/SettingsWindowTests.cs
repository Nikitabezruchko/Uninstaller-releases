using NSubstitute;
using Uninstaller.App.Dialogs;
using Uninstaller.App.SettingsWindow;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Settings;

namespace Uninstaller.App.Tests.SettingsWindow;

/// <summary>F-062: the settings window on fakes (S-17: no real folder, registry or settings file).</summary>
public sealed class SettingsWindowTests
{
    private static readonly AppSettings Custom = new()
    {
        Language = AppLanguage.Ru,
        Theme = AppTheme.Light,
        AutoRefresh = false,
        ShowSystemComponents = true,
        ShowLowConfidence = false,
        SilentUninstall = true,
        CloseProcesses = false,
        QuarantineRetentionDays = 7,
        QuarantineLimitBytes = 20L << 30,
        PermanentDeleteThresholdBytes = 500L << 20,
        QuarantineFolder = @"C:\Q1",
        PreviousQuarantineFolders = new PathList([@"C:\Old", @"C:\Older"]),
    };

    // ---- AC-1, AC-2 ----

    [Fact]
    public void Open_ShowsEveryValueOfTheSnapshot_UnitChosen_NoIo_AC1()
    {
        var rig = new SettingsRig(Custom);

        var form = rig.NewForm();

        Assert.Equal(AppLanguage.Ru, form.Language);
        Assert.Equal(AppTheme.Light, form.Theme);
        Assert.False(form.AutoRefresh);
        Assert.True(form.ShowSystemComponents);
        Assert.False(form.ShowLowConfidence);
        Assert.True(form.SilentUninstall);
        Assert.False(form.CloseProcesses);
        Assert.Equal("7", form.RetentionText);
        Assert.Equal("20", form.LimitText);
        Assert.Equal(("500", ThresholdUnit.Mb), (form.ThresholdText, form.SelectedThresholdUnit));
        Assert.Equal(@"C:\Q1", form.FolderText);
        Assert.Contains("2", form.PreviousFoldersHint, StringComparison.Ordinal);
        Assert.Empty(rig.Calls);
        _ = rig.Store.DidNotReceive().LoadAsync(Arg.Any<CancellationToken>());
        Assert.Empty(rig.Saved);

        var oneGb = new SettingsRig(Custom with { PermanentDeleteThresholdBytes = 1L << 30 }).NewForm();
        Assert.Equal(("1", ThresholdUnit.Gb), (oneGb.ThresholdText, oneGb.SelectedThresholdUnit));
    }

    [Fact]
    public void ExplorerMenu_UnavailableForAnotherAccount_KeepsTheSavedValue_F078()
    {
        var rig = new SettingsRig(Custom with { ExplorerMenuEnabled = true });
        var form = new SettingsFormViewModel(
            rig.Store, rig.L, rig.Operations, rig.Picker, rig.System.Environment, rig.Saver, rig.Checker, explorerMenuAvailable: false);

        form.ExplorerMenuEnabled = false; // the switch is disabled in the view

        Assert.True(form.IsExplorerMenuUnavailable);
        Assert.Empty(rig.Saved);
        Assert.True(rig.Current.ExplorerMenuEnabled);
    }

    // ---- AC-2: every change is saved at once ----

    [Fact]
    public void SwitchesAndLists_EachChangeIsOneWriteOfThatSetting_AC2()
    {
        var rig = new SettingsRig();
        var form = rig.NewForm();
        var expected = rig.Current;

        void Check(AppSettings next)
        {
            expected = next;
            Assert.Equal(expected, rig.Current);
        }

        form.Language = AppLanguage.Ru;
        Check(expected with { Language = AppLanguage.Ru });
        form.Theme = AppTheme.Light;
        Check(expected with { Theme = AppTheme.Light });
        form.AutoRefresh = !form.AutoRefresh;
        Check(expected with { AutoRefresh = form.AutoRefresh });
        form.ShowSystemComponents = !form.ShowSystemComponents;
        Check(expected with { ShowSystemComponents = form.ShowSystemComponents });
        form.ShowLowConfidence = !form.ShowLowConfidence;
        Check(expected with { ShowLowConfidence = form.ShowLowConfidence });
        form.ShowOtherPrograms = !form.ShowOtherPrograms;
        Check(expected with { ShowOtherPrograms = form.ShowOtherPrograms });
        form.SilentUninstall = !form.SilentUninstall;
        Check(expected with { SilentUninstall = form.SilentUninstall });
        form.CloseProcesses = !form.CloseProcesses;
        Check(expected with { CloseProcesses = form.CloseProcesses });
        form.UseFileQuarantine = false; // S-12: on by default, off only by the person
        Check(expected with { UseFileQuarantine = false });
        form.ExplorerMenuEnabled = true;
        Check(expected with { ExplorerMenuEnabled = true });
        form.CheckUpdatesAutomatically = false;
        Check(expected with { CheckUpdatesAutomatically = false });
        Assert.Equal(11, rig.Saved.Count);
    }

    [Fact]
    public void OpenAndCloseUntouched_NothingWritten_FractionalValuesNotRounded_AC2()
    {
        var rig = new SettingsRig(Custom with { QuarantineLimitBytes = (3L << 30) + 5, PermanentDeleteThresholdBytes = (500L << 20) + 7 });
        var dialog = rig.NewDialog();
        var form = (SettingsFormViewModel)dialog.Body!;

        form.CommitNumbersCommand.Execute(null); // the focus walked through the fields
        dialog.CancelCommand.Execute(null);

        Assert.Empty(rig.Saved);
    }

    [Fact]
    public async Task QuickChanges_AreWrittenOneAfterAnother_NoneLost_AC2()
    {
        var rig = new SettingsRig { SaveGate = new TaskCompletionSource() };
        var form = rig.NewForm();

        form.AutoRefresh = false;
        form.AutoRefresh = true;
        form.AutoRefresh = false;
        form.SilentUninstall = true;
        rig.SaveGate.SetResult();
        await form.Pending;

        Assert.False(rig.Current.AutoRefresh);
        Assert.True(rig.Current.SilentUninstall);
        Assert.False(form.AutoRefresh);
    }

    [Fact]
    public async Task QueuedWrites_DoNotNeedTheUiThread_LastWriteCoversThemAll_AC2()
    {
        var rig = new SettingsRig { SaveGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new BlockedUiThread());
        try
        {
            var form = rig.NewForm();
            form.AutoRefresh = false;
            form.SilentUninstall = true;
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        rig.SaveGate.SetResult(); // the application is exiting: the continuations of the UI thread never run
        await rig.Saver.LastWrite.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.False(rig.Current.AutoRefresh);
        Assert.True(rig.Current.SilentUninstall);
    }

    private sealed class BlockedUiThread : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
        }
    }

    // ---- AC-3, AC-4: number fields ----

    [Theory]
    [InlineData("0", "10", "1", ThresholdUnit.Gb, false)]
    [InlineData("366", "10", "1", ThresholdUnit.Gb, false)]
    [InlineData("abc", "10", "1", ThresholdUnit.Gb, false)]
    [InlineData("", "10", "1", ThresholdUnit.Gb, false)]
    [InlineData("1.5", "10", "1", ThresholdUnit.Gb, false)]
    [InlineData("30", "0", "1", ThresholdUnit.Gb, false)]
    [InlineData("30", "1025", "1", ThresholdUnit.Gb, false)]
    [InlineData("30", "10", "99", ThresholdUnit.Mb, false)]
    [InlineData("30", "10", "101", ThresholdUnit.Gb, false)]
    [InlineData("1", "1", "100", ThresholdUnit.Mb, true)]
    [InlineData("365", "1024", "100", ThresholdUnit.Gb, true)]
    public void Numbers_OutOfRangeOrBroken_ShowErrorAndAreNotSaved_BoundariesPass_AC3(
        string days, string limit, string threshold, ThresholdUnit unit, bool valid)
    {
        var rig = new SettingsRig();
        var form = rig.NewForm();

        form.SelectedThresholdUnit = unit;
        rig.Saved.Clear(); // the unit alone may be a valid change
        form.RetentionText = days;
        form.LimitText = limit;
        form.ThresholdText = threshold;
        Assert.Empty(rig.Saved); // typing saves nothing
        form.CommitNumbersCommand.Execute(null);

        Assert.Equal(valid, form.RetentionError is null && form.LimitError is null && form.ThresholdError is null);
        if (!valid)
        {
            var saved = rig.Current;
            Assert.InRange(saved.QuarantineRetentionDays, AppSettings.MinRetentionDays, AppSettings.MaxRetentionDays);
            Assert.InRange(saved.QuarantineLimitBytes, AppSettings.MinQuarantineLimitBytes, AppSettings.MaxQuarantineLimitBytes);
            Assert.InRange(saved.PermanentDeleteThresholdBytes, AppSettings.MinPermanentDeleteThresholdBytes, AppSettings.MaxPermanentDeleteThresholdBytes);
        }
    }

    [Fact]
    public void Numbers_SavedWhenTheInputEnds_InvalidKeepsTheOldValue_AC4()
    {
        var rig = new SettingsRig();
        var form = rig.NewForm();

        form.RetentionText = "6";
        form.RetentionText = "60";
        Assert.Empty(rig.Saved);
        form.CommitNumbersCommand.Execute(null);
        Assert.Equal(60, rig.Current.QuarantineRetentionDays);
        Assert.Single(rig.Saved);

        form.RetentionText = "900";
        form.LimitText = "20";
        form.CommitNumbersCommand.Execute(null);

        Assert.NotNull(form.RetentionError);
        Assert.Equal(60, rig.Current.QuarantineRetentionDays);
        Assert.Equal(20L << 30, rig.Current.QuarantineLimitBytes);
    }

    [Fact]
    public void ThresholdUnit_SavedAtOnceWhenThePairIsValid_AC4()
    {
        var rig = new SettingsRig(Custom);
        var form = rig.NewForm(); // 500 MB

        form.SelectedThresholdUnit = ThresholdUnit.Gb; // 500 GB is out of range
        Assert.NotNull(form.ThresholdError);
        Assert.Empty(rig.Saved);

        form.ThresholdText = "2";
        form.SelectedThresholdUnit = ThresholdUnit.Mb;
        form.SelectedThresholdUnit = ThresholdUnit.Gb;
        Assert.Equal(2L << 30, rig.Current.PermanentDeleteThresholdBytes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Closing_KeepsTypedValidNumbers_ByPersonAndByApplication_AC4(bool byPerson)
    {
        var rig = new SettingsRig();
        rig.Dialogs.Handler = d =>
        {
            var form = (SettingsFormViewModel)((SettingsDialogViewModel)d).Body!;
            form.RetentionText = "45";
            form.LimitText = "9999";
            if (byPerson)
            {
                d.CancelCommand.Execute(null);
            }
            else
            {
                d.Cancel();
            }

            return Task.CompletedTask;
        };

        await rig.Service.OpenAsync();

        Assert.Equal(45, rig.Current.QuarantineRetentionDays);
        Assert.Equal(new AppSettings { QuarantineFolder = SettingsRig.Folder }.QuarantineLimitBytes, rig.Current.QuarantineLimitBytes);
        Assert.Single(rig.Dialogs.Shown);
    }

    // ---- AC-5, AC-7: the folder ----

    [Fact]
    public async Task FolderChange_GuardThenConfirmThenSave_ThenTheWindowIsBack_AC5()
    {
        var rig = new SettingsRig(new AppSettings { QuarantineFolder = SettingsRig.Folder, PreviousQuarantineFolders = new PathList([@"C:\Q1"]) });
        rig.Dialogs.Handler = async d =>
        {
            switch (d)
            {
                case SettingsDialogViewModel window when rig.Dialogs.Shown.Count == 1:
                    var form = (SettingsFormViewModel)window.Body!;
                    form.FolderText = @"C:\Parent\Q2";
                    await form.CommitFolderCommand.ExecuteAsync(null);
                    Assert.Equal(["guard"], rig.Calls); // nothing is saved before the confirmation
                    break;
                case FolderChangeConfirmViewModel:
                    rig.Calls.Add("confirm");
                    d.Buttons.Single(b => b.IsPrimary).Command.Execute(null);
                    break;
                default:
                    d.CancelCommand.Execute(null);
                    break;
            }
        };

        await rig.Service.OpenAsync();

        Assert.Equal(["guard", "confirm", "save"], rig.Calls);
        var saved = Assert.Single(rig.Saved);
        Assert.Equal(@"C:\Parent\Q2", saved.QuarantineFolder);
        Assert.Equal([@"C:\Q1"], saved.PreviousQuarantineFolders); // AC-12: the list given to the store is the one of the snapshot
        var confirm = Assert.IsType<FolderChangeConfirmViewModel>(rig.Dialogs.Shown[1]);
        Assert.Contains(rig.L.Format("Settings.Confirm.Message", @"C:\Parent\Q2"), confirm.Message, StringComparison.Ordinal);
        Assert.IsType<SettingsDialogViewModel>(rig.Dialogs.Shown[2]);
        Assert.Equal(3, rig.Dialogs.Shown.Count);
    }

    [Fact]
    public async Task FolderChange_ConfirmCancelled_FieldReverted_NoSecondQuestionOnClose_AC7()
    {
        var rig = new SettingsRig();
        SettingsFormViewModel? form = null;
        rig.Dialogs.Handler = async d =>
        {
            switch (d)
            {
                case SettingsDialogViewModel window when rig.Dialogs.Shown.Count == 1:
                    form = (SettingsFormViewModel)window.Body!;
                    form.FolderText = @"C:\Parent\Q2";
                    await form.CommitFolderCommand.ExecuteAsync(null);
                    break;
                case FolderChangeConfirmViewModel confirm:
                    confirm.Buttons.Single(b => b.IsCancel).Command.Execute(null);
                    break;
                default:
                    d.CancelCommand.Execute(null);
                    break;
            }
        };

        await rig.Service.OpenAsync();

        Assert.Empty(rig.Saved);
        Assert.Equal(3, rig.Dialogs.Shown.Count);
        Assert.Equal(SettingsRig.Folder, form!.FolderText);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClosedWithTypedFolder_AsksOnceAndEnds_AC7(bool accept)
    {
        var rig = new SettingsRig();
        rig.Dialogs.Handler = d =>
        {
            if (d is SettingsDialogViewModel window)
            {
                ((SettingsFormViewModel)window.Body!).FolderText = @"C:\Parent\Q2";
                window.CancelCommand.Execute(null);
            }
            else
            {
                d.Buttons.Single(b => accept ? b.IsPrimary : b.IsCancel).Command.Execute(null);
            }

            return Task.CompletedTask;
        };

        await rig.Service.OpenAsync();

        Assert.Equal(2, rig.Dialogs.Shown.Count);
        Assert.Equal(accept ? @"C:\Parent\Q2" : SettingsRig.Folder, rig.Current.QuarantineFolder);
    }

    [Fact]
    public async Task ClosedByApplication_TypedFolder_NoQuestion()
    {
        var rig = new SettingsRig();
        rig.Dialogs.Handler = d =>
        {
            ((SettingsFormViewModel)((SettingsDialogViewModel)d).Body!).FolderText = @"C:\Parent\Q2";
            d.Cancel();
            return Task.CompletedTask;
        };

        await rig.Service.OpenAsync();

        Assert.Single(rig.Dialogs.Shown);
        Assert.Empty(rig.Calls);
    }

    [Fact]
    public async Task ClosedWithRefusedFolder_WindowShowsTheReasonOnce_ThenCloses_AC6()
    {
        var rig = new SettingsRig { GuardAnswer = _ => SettingsRig.Reject(SafetyReason.ProtectedFolder) };
        string? shownError = null;
        rig.Dialogs.Handler = d =>
        {
            var form = (SettingsFormViewModel)((SettingsDialogViewModel)d).Body!;
            if (rig.Dialogs.Shown.Count == 1)
            {
                form.FolderText = @"C:\Windows\Q";
            }
            else
            {
                shownError = form.FolderError;
            }

            d.CancelCommand.Execute(null);
            return Task.CompletedTask;
        };

        await rig.Service.OpenAsync();

        Assert.Equal(2, rig.Dialogs.Shown.Count);
        Assert.Equal(rig.L["Settings.FolderReason.Protected"], shownError);
        Assert.Empty(rig.Saved);
    }

    // ---- AC-6 ----

    [Theory]
    [InlineData(SafetyReason.ProtectedFolder, "Settings.FolderReason.Protected")]
    [InlineData(SafetyReason.NotOnSystemVolume, "Settings.FolderReason.NotSystemVolume")]
    [InlineData(SafetyReason.InsideQuarantine, "Settings.FolderReason.InsideQuarantine")]
    [InlineData(SafetyReason.TargetIsReparsePoint, "Settings.FolderReason.Link")]
    [InlineData(SafetyReason.CheckFailed, "Settings.Folder.CheckFailed")]
    [InlineData(SafetyReason.SharedDll, "Settings.FolderReason.Other")]
    public async Task GuardRefuses_NothingSaved_ReasonShown_TextKept_AC6(SafetyReason reason, string key)
    {
        var rig = new SettingsRig { GuardAnswer = _ => SettingsRig.Reject(reason) };
        var dialog = rig.NewDialog();
        var form = (SettingsFormViewModel)dialog.Body!;
        form.FolderText = @"C:\Windows\Q";

        await form.CommitFolderCommand.ExecuteAsync(null);

        Assert.Equal(rig.L[key], form.FolderError);
        Assert.True(form.HasFolderError);
        Assert.False(dialog.IsCompleted());
        Assert.Empty(rig.Saved);
        Assert.Equal(@"C:\Windows\Q", form.FolderText);
    }

    [Theory]
    [InlineData(@"C:\Parent\Q", true, "Settings.Folder.CheckFailed")]
    [InlineData(@"C:\NoSuch\Q", false, "Settings.Folder.ParentMissing")]
    public async Task GuardThrowsOrParentMissing_Refused_AC6(string folder, bool guardThrows, string key)
    {
        var rig = new SettingsRig();
        if (guardThrows)
        {
            rig.GuardAnswer = _ => throw new InvalidOperationException("boom");
        }

        var form = rig.NewForm();
        form.FolderText = folder;

        await form.CommitFolderCommand.ExecuteAsync(null);

        Assert.Equal(rig.L[key], form.FolderError);
        Assert.Empty(rig.Saved);
    }

    [Fact]
    public async Task SameFolderIgnoringCaseAndSeparator_IsNotAFolderChange_NoGuard()
    {
        var rig = new SettingsRig();
        var form = rig.NewForm();
        form.FolderText = SettingsRig.Folder.ToUpperInvariant() + @"\";

        await form.CommitFolderCommand.ExecuteAsync(null);

        Assert.Empty(rig.Calls);
    }

    [Fact]
    public async Task BlankFolder_ErrorOnCommit_DroppedOnClose_AC6()
    {
        var rig = new SettingsRig();
        var form = rig.NewForm();
        form.FolderText = "  ";

        await form.CommitFolderCommand.ExecuteAsync(null);

        Assert.Equal(rig.L["Settings.FolderReason.NotNormalizable"], form.FolderError);
        Assert.Empty(rig.Calls);

        rig.Dialogs.Handler = d =>
        {
            ((SettingsFormViewModel)((SettingsDialogViewModel)d).Body!).FolderText = string.Empty;
            d.CancelCommand.Execute(null);
            return Task.CompletedTask;
        };
        await rig.Service.OpenAsync();
        Assert.Single(rig.Dialogs.Shown);
        Assert.Empty(rig.Calls);
    }

    // ---- AC-8 ----

    [Theory]
    [InlineData(SettingsSaveResult.InvalidQuarantineFolder, "Settings.Save.InvalidFolder")]
    [InlineData(SettingsSaveResult.DataDirectoryUnusable, "Settings.Save.DataDirectory")]
    [InlineData(SettingsSaveResult.WriteFailed, "Settings.Save.WriteFailed")]
    [InlineData(SettingsSaveResult.TempFileBlocked, "Settings.Save.TempBlocked")]
    public void StoreRefuses_SwitchGoesBack_OwnMessage_NoSecondWrite_AC8(SettingsSaveResult result, string key)
    {
        var rig = new SettingsRig { SaveResult = result };
        var form = rig.NewForm();

        form.UseFileQuarantine = false;

        Assert.True(form.UseFileQuarantine);
        Assert.Equal(rig.L[key], form.SaveError);
        Assert.Single(rig.Saved);
    }

    [Fact]
    public async Task FailedWrite_MessageStays_AQueuedChangeStillSaved_ClearedByTheNextChange_AC8()
    {
        var rig = new SettingsRig { SaveGate = new TaskCompletionSource() };
        rig.SaveResults.Enqueue(SettingsSaveResult.WriteFailed);
        var form = rig.NewForm();
        form.AutoRefresh = false;
        form.SilentUninstall = true;
        rig.SaveGate.SetResult();
        await form.Pending;

        Assert.True(form.AutoRefresh);
        Assert.True(rig.Current.SilentUninstall);
        Assert.NotNull(form.SaveError);

        form.AutoRefresh = false;
        Assert.Null(form.SaveError);
        Assert.False(rig.Current.AutoRefresh);
    }

    [Fact]
    public void StoreThrows_FailedMessage_NoExceptionOut_AC8()
    {
        var rig = new SettingsRig();
        rig.Store.UpdateAsync(Arg.Any<Func<AppSettings, AppSettings>>(), Arg.Any<CancellationToken>())
            .Returns<Task<SettingsSaveResult>>(_ => throw new ArgumentOutOfRangeException("x"));
        var form = rig.NewForm();

        form.AutoRefresh = false;

        Assert.Equal(rig.L["Settings.Save.Failed"], form.SaveError);
        Assert.True(form.AutoRefresh);
    }

    [Fact]
    public async Task SaveAfterConfirmationFails_FieldRevertedWithMessage_AC8()
    {
        var rig = new SettingsRig { SaveResult = SettingsSaveResult.WriteFailed };
        var form = rig.NewForm();
        form.FolderText = @"C:\Parent\Q2";

        Assert.False(await form.ApplyFolderAsync(@"C:\Parent\Q2"));

        Assert.Equal(SettingsRig.Folder, form.FolderText);
        Assert.Equal(rig.L["Settings.Save.WriteFailed"], form.SaveError);
    }

    // ---- AC-10 ----

    [Fact]
    public async Task OperationRunning_FolderControlsOff_OtherSettingsSaved_AC10()
    {
        var rig = new SettingsRig();
        rig.Operations.IsOperationRunning = true;
        var form = rig.NewForm();
        Assert.False(form.IsFolderEditable);
        Assert.False(form.BrowseCommand.CanExecute(null));
        Assert.False(form.ResetFolderCommand.CanExecute(null));

        form.FolderText = @"C:\Parent\Q2"; // even if forced in: the stored folder is kept
        await form.CommitFolderCommand.ExecuteAsync(null);
        form.Theme = AppTheme.Light;

        Assert.Equal(AppTheme.Light, rig.Current.Theme);
        Assert.Equal(SettingsRig.Folder, rig.Current.QuarantineFolder);
        Assert.Equal(["save"], rig.Calls);

        rig.Operations.IsOperationRunning = false; // the next opening
        Assert.True(rig.NewForm().BrowseCommand.CanExecute(null));
    }

    [Fact]
    public async Task OperationStartsWhileWindowIsOpen_FolderChangeIsRefusedAtTheLastMoment_AC10()
    {
        var rig = new SettingsRig();
        var form = rig.NewForm();
        form.FolderText = @"C:\Parent\Q2";
        rig.Operations.IsOperationRunning = true;

        Assert.False(await form.ApplyFolderAsync(@"C:\Parent\Q2"));

        Assert.Equal(rig.L["Settings.Folder.OperationRunning"], form.FolderError);
        Assert.Equal(SettingsRig.Folder, form.FolderText);
        Assert.Empty(rig.Saved);
    }

    [Fact]
    public async Task Browse_And_Default_CheckTheChosenFolderAtOnce_FR9()
    {
        var rig = new SettingsRig(Custom);
        var form = rig.NewForm();
        rig.Picker.Answer = @"C:\Parent\Chosen";

        await form.BrowseCommand.ExecuteAsync(null);
        Assert.Equal(@"C:\Parent\Chosen", form.FolderText);
        Assert.Equal(["guard"], rig.Calls);

        await form.ResetFolderCommand.ExecuteAsync(null);
        Assert.Equal(SettingsRig.Folder, form.FolderText);
        Assert.Equal(["guard", "guard"], rig.Calls);
    }

    // ---- AC-11 ----

    [Fact]
    public async Task GuardIsSlow_UiIsNotBlocked_ClosingWaitsForTheCheck_AC11()
    {
        var rig = new SettingsRig { GuardGate = new ManualResetEventSlim(false) };
        var confirms = 0;
        var callerThread = Environment.CurrentManagedThreadId;
        rig.Dialogs.Handler = d =>
        {
            if (d is SettingsDialogViewModel window)
            {
                var form = (SettingsFormViewModel)window.Body!;
                form.FolderText = @"C:\Parent\Q2";
                var running = form.CommitFolderCommand.ExecuteAsync(null); // returns at once although the guard waits
                Assert.False(running.IsCompleted);
                window.CancelCommand.Execute(null); // the cross works meanwhile
            }
            else
            {
                confirms++;
                d.Cancel();
            }

            return Task.CompletedTask;
        };

        var open = rig.Service.OpenAsync();
        Assert.False(open.IsCompleted);
        Assert.True(SpinWait.SpinUntil(() => !rig.GuardThreads.IsEmpty, TimeSpan.FromSeconds(10)));
        rig.GuardGate.Set();
        await open;

        Assert.Equal(1, confirms);
        Assert.All(rig.GuardThreads, id => Assert.NotEqual(callerThread, id));
        Assert.Single(rig.GuardThreads); // one check, not a second one on close
    }

    // ---- shell: one window at a time ----

    [Fact]
    public async Task OpenTwice_OnlyOneWindow_Open()
    {
        var rig = new SettingsRig();
        var release = new TaskCompletionSource();
        rig.Dialogs.Handler = async d =>
        {
            await release.Task;
            d.Cancel();
        };

        var first = rig.Service.OpenAsync();
        await rig.Service.OpenAsync(); // the second call returns at once
        Assert.True(rig.Service.IsOpen);
        Assert.Single(rig.Dialogs.Shown);

        release.SetResult();
        await first;
        Assert.False(rig.Service.IsOpen);
    }
}

internal static class SettingsTestExtensions
{
    public static bool IsCompleted(this DialogViewModel dialog) => dialog.IsCompleted;
}
