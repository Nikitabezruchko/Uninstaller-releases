using System.Text;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Tests.Storage;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Storage.StorageWorld;

namespace Uninstaller.Core.Tests.Settings;

/// <summary>F-004: defaults, field-by-field reading, atomic save, quarantine folders (S-03: the previous list never shrinks).</summary>
public sealed class SettingsStoreTests
{
    private const string DefaultQuarantine = @"C:\$UninstallerQuarantine";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- defaults (AC-1, AC-2; F-006 AC-13) ----

    [Fact]
    public async Task NoFile_RussianWindows_DefaultsOfTable_FileNotCreated_AC1()
    {
        var world = new StorageWorld();
        world.System.Environment.SetUiCulture("ru-RU");
        var store = world.CreateSettingsStore();

        var settings = await store.LoadAsync(Ct);

        var expected = new AppSettings
        {
            Theme = AppTheme.Dark,
            Language = AppLanguage.Ru,
            AutoRefresh = true,
            ShowSystemComponents = false,
            SilentUninstall = true,
            ShowLowConfidence = true,
            QuarantineRetentionDays = 30,
            QuarantineFolder = DefaultQuarantine,
            PreviousQuarantineFolders = PathList.Empty,
        };
        Assert.Equal(expected, settings);
        Assert.Same(settings, store.Current);
        Assert.False(world.Fs.Exists(SettingsPath));
    }

    [Theory]
    [InlineData("de-AT", AppLanguage.De)]
    [InlineData("es-MX", AppLanguage.Es)]
    [InlineData("fr", AppLanguage.Fr)]
    [InlineData("uk-UA", AppLanguage.Uk)]
    [InlineData("pl-PL", AppLanguage.En)]
    [InlineData("en-US", AppLanguage.En)]
    public async Task NoFile_LanguageOfWindows_OrEnglish_AC2(string uiCulture, AppLanguage expected)
    {
        var world = new StorageWorld();
        world.System.Environment.SetUiCulture(uiCulture);

        var settings = await world.CreateSettingsStore().LoadAsync(Ct);

        Assert.Equal(expected, settings.Language);
    }

    [Fact]
    public void EveryLanguage_SurvivesSaving()
    {
        var defaults = new AppSettings { QuarantineFolder = DefaultQuarantine };
        Assert.All(Enum.GetValues<AppLanguage>(), language =>
        {
            var content = SettingsSerializer.Write(defaults with { Language = language, ShowOtherPrograms = true });
            var read = SettingsSerializer.Read(content, defaults, @"C:\", Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            Assert.Equal(language, read!.Language);
            Assert.True(read.ShowOtherPrograms);
        });
    }

    [Fact]
    public void Current_BeforeLoad_Throws()
    {
        var store = new StorageWorld().CreateSettingsStore();

        Assert.Throws<InvalidOperationException>(() => store.Current);
        Assert.Throws<InvalidOperationException>(() => { _ = store.SaveAsync(store.Current, Ct); });
    }

    // ---- unusable data directory (AC-5) ----

    [Fact]
    public async Task DataDirectoryIsJunction_DefaultsInMemory_SaveFails_NothingChanged_AC5()
    {
        var world = new StorageWorld();
        world.Fs.AddFile(@"C:\Windows\System32\settings.json", """{"theme":"Light"}""").AddJunction(Root, @"C:\Windows\System32");
        var store = world.CreateSettingsStore();

        var loaded = await store.LoadAsync(Ct);
        var result = await store.SaveAsync(loaded with { Theme = AppTheme.Light }, Ct);

        Assert.Equal(AppTheme.Dark, loaded.Theme);
        Assert.Equal(SettingsSaveResult.DataDirectoryUnusable, result);
        Assert.True(world.Mutations.IsEmpty);
        Assert.NotEmpty(world.SettingsLog.Errors);
        Assert.NotEmpty(world.DataDirectoryLog.Errors);
    }

    [Fact]
    public async Task HostileDirectory_PlantedSettingsNeverRead()
    {
        var world = new StorageWorld().WithSettingsFile("""{"theme":"Light","previousQuarantineFolders":[]}""");
        world.Fs.SetOwner(Root, ForeignSid);
        var readsBeforeMove = 0;
        world.Fs.OnOperation = (operation, _) =>
        {
            if (operation == FakeFileSystemOperation.ReadAllBytes && !world.Mutations.All.Any(m => m.Kind == MutationKind.Move))
            {
                readsBeforeMove++;
            }
        };

        var settings = await world.CreateSettingsStore().LoadAsync(Ct);

        Assert.Equal(AppTheme.Dark, settings.Theme);
        Assert.Equal(0, readsBeforeMove);
        Assert.True(world.Fs.Exists(Root + @".untrusted-20260115-120000\settings.json"));
    }

    // ---- reading (AC-6, AC-7, AC-8, AC-15, AC-16) ----

    [Fact]
    public async Task UnknownFieldIgnored_MissingFieldDefault_AC6()
    {
        var world = new StorageWorld().WithPreparedRoot().WithSettingsFile("""{"schemaVersion":1,"theme":"Light","foo":1}""");

        var settings = await world.CreateSettingsStore().LoadAsync(Ct);

        Assert.Equal(AppTheme.Light, settings.Theme);
        Assert.Empty(world.SettingsLog.Warnings);
        Assert.Empty(world.SettingsLog.Errors);
    }

    [Fact]
    public async Task InvalidFields_EachFallsBackToItsDefault_OneWarningPerField_AC7()
    {
        var world = new StorageWorld().WithPreparedRoot().WithSettingsFile(
            """{"schemaVersion":1,"quarantineRetentionDays":0,"permanentDeleteThresholdBytes":-5,"theme":"Purple","language":"en","silentUninstall":true}""");
        world.System.Environment.SetUiCulture("ru-RU");

        var settings = await world.CreateSettingsStore().LoadAsync(Ct);

        Assert.Equal(30, settings.QuarantineRetentionDays);
        Assert.Equal(AppTheme.Dark, settings.Theme);
        Assert.Equal(AppLanguage.En, settings.Language);
        Assert.True(settings.SilentUninstall);
        Assert.Equal(2, world.SettingsLog.Warnings.Count); // the retired threshold key is not a field any more
    }

    [Theory]
    [InlineData("""{"quarantineRetentionDays":"30"}""")]
    [InlineData("""{"quarantineRetentionDays":30.5}""")]
    [InlineData("""{"quarantineRetentionDays":366}""")]
    public async Task NumberAsStringOrOutOfRange_Default(string json)
    {
        var world = new StorageWorld().WithPreparedRoot().WithSettingsFile(json);

        var settings = await world.CreateSettingsStore().LoadAsync(Ct);

        Assert.Equal(30, settings.QuarantineRetentionDays);
        Assert.Single(world.SettingsLog.Warnings);
    }

    [Fact]
    public async Task Utf8Bom_Read()
    {
        var world = new StorageWorld().WithPreparedRoot();
        world.Fs.AddFile(SettingsPath, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("""{"theme":"Light"}""")]);

        var settings = await world.CreateSettingsStore().LoadAsync(Ct);

        Assert.Equal(AppTheme.Light, settings.Theme);
    }

    [Theory]
    [InlineData("""{"theme": """)]
    [InlineData("[1,2]")]
    [InlineData("not json")]
    public async Task Unreadable_RenamedToBad_Defaults_NoNewFile_AC8(string content)
    {
        var world = new StorageWorld(new DateTimeOffset(2026, 12, 7, 10, 15, 30, TimeSpan.Zero)).WithPreparedRoot().WithSettingsFile(content);

        var settings = await world.CreateSettingsStore().LoadAsync(Ct);

        Assert.Equal(AppTheme.Dark, settings.Theme);
        Assert.False(world.Fs.Exists(SettingsPath));
        Assert.Equal(Encoding.UTF8.GetBytes(content), world.Fs.ReadAllBytes(SettingsPath + ".bad-20261207-101530"));
        Assert.NotEmpty(world.SettingsLog.Errors);
    }

    [Fact]
    public async Task InvalidUtf8_Unreadable_SecondBadNameGetsSuffix()
    {
        var world = new StorageWorld().WithPreparedRoot();
        world.Fs.AddFile(SettingsPath, [(byte)'{', 0xC3, 0x28, (byte)'}']).AddFile(SettingsPath + ".bad-20260115-120000", "old");

        await world.CreateSettingsStore().LoadAsync(Ct);

        Assert.True(world.Fs.Exists(SettingsPath + ".bad-20260115-120000-2"));
        Assert.Equal("old"u8.ToArray(), world.Fs.ReadAllBytes(SettingsPath + ".bad-20260115-120000"));
    }

    [Fact]
    public async Task BusyAtLoad_NotRenamed_Defaults_SaveKeepsPreviousFoldersFromDisk()
    {
        var world = new StorageWorld().WithPreparedRoot().WithSettingsFile(
            """{"quarantineFolder":"C:\\Q2","previousQuarantineFolders":["C:\\Q1"]}""");
        world.Fs.MarkBusy(SettingsPath, blockReads: true);
        var store = world.CreateSettingsStore();

        var loaded = await store.LoadAsync(Ct);
        world.Fs.ReleaseBusy(SettingsPath);
        var result = await store.SaveAsync(loaded with { Theme = AppTheme.Light }, Ct);

        Assert.Equal(DefaultQuarantine, loaded.QuarantineFolder);
        Assert.Equal(SettingsSaveResult.Saved, result);
        Assert.Equal([@"C:\Q1", @"C:\Q2"], store.Current.PreviousQuarantineFolders);
        Assert.DoesNotContain(world.Mutations.All, m => m.Kind == MutationKind.Move);
    }

    [Fact]
    public async Task FieldOfTheRemovedInstallTracking_IsIgnored_OtherFieldsAreKept_AndItIsNotWrittenBack()
    {
        var world = new StorageWorld().WithPreparedRoot().WithSettingsFile("""{"trackInstallsInBackground":true,"silentUninstall":true}""");
        var store = world.CreateSettingsStore();

        Assert.True((await store.LoadAsync(Ct)).SilentUninstall);
        Assert.DoesNotContain("trackInstalls", System.Text.Encoding.UTF8.GetString(SettingsSerializer.Write(store.Current)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExplorerMenuEnabled_OffByDefault_RoundTrips_F078()
    {
        var world = new StorageWorld().WithPreparedRoot().WithSettingsFile("""{"explorerMenuEnabled":"yes"}""");
        var store = world.CreateSettingsStore();
        Assert.False((await store.LoadAsync(Ct)).ExplorerMenuEnabled);

        Assert.Equal(SettingsSaveResult.Saved, await store.SaveAsync(store.Current with { ExplorerMenuEnabled = true }, Ct));

        Assert.True((await world.CreateSettingsStore().LoadAsync(Ct)).ExplorerMenuEnabled);
    }

    [Fact]
    public async Task BusyAtLoadAndSave_SaveFails_FileUntouched()
    {
        var world = new StorageWorld().WithPreparedRoot().WithSettingsFile("""{"previousQuarantineFolders":["C:\\Q1"]}""");
        world.Fs.MarkBusy(SettingsPath, blockReads: true);
        var store = world.CreateSettingsStore();

        var loaded = await store.LoadAsync(Ct);
        var result = await store.SaveAsync(loaded, Ct);

        Assert.Equal(SettingsSaveResult.WriteFailed, result);
        Assert.DoesNotContain(world.Mutations.All, m => m.Kind == MutationKind.WriteFileAtomic && m.Target == SettingsPath);
    }

    [Fact]
    public async Task CurrentFolderOnOtherVolume_DefaultUsed_ValueKeptAsPrevious_AC15()
    {
        var world = new StorageWorld().WithPreparedRoot().WithSettingsFile("""{"quarantineFolder":"D:\\Q"}""");

        var settings = await world.CreateSettingsStore().LoadAsync(Ct);

        Assert.Equal(DefaultQuarantine, settings.QuarantineFolder);
        Assert.Equal([@"D:\Q"], settings.PreviousQuarantineFolders);
        Assert.Single(world.SettingsLog.Warnings);
    }

    [Fact]
    public async Task ForwardSlashes_PreviousKeptAsWindowsPath_CurrentRejectedButKeptAsPrevious_R1_5()
    {
        var world = new StorageWorld().WithPreparedRoot().WithSettingsFile(
            """{"quarantineFolder":"C:/Q","previousQuarantineFolders":["C:/Old"]}""");

        var settings = await world.CreateSettingsStore().LoadAsync(Ct);

        Assert.Equal(DefaultQuarantine, settings.QuarantineFolder);
        Assert.Equal([@"C:\Old", @"C:\Q"], settings.PreviousQuarantineFolders);
    }

    [Fact]
    public async Task RepeatedFolderField_EveryValueNotCurrentKeptAsPrevious_R1_6()
    {
        var world = new StorageWorld().WithPreparedRoot().WithSettingsFile(
            """{"quarantineFolder":"D:\\Bad","quarantineFolder":"C:\\A","quarantineFolder":"C:\\B"}""");

        var settings = await world.CreateSettingsStore().LoadAsync(Ct);

        Assert.Equal(@"C:\B", settings.QuarantineFolder);
        Assert.Equal([@"D:\Bad", @"C:\A"], settings.PreviousQuarantineFolders);
    }

    [Fact]
    public async Task Reload_FileBusy_PreviousFoldersInMemoryNotShortened_R1_3()
    {
        var world = new StorageWorld().WithPreparedRoot().WithSettingsFile(
            """{"quarantineFolder":"C:\\Q2","previousQuarantineFolders":["C:\\Q1"]}""");
        var store = world.CreateSettingsStore();
        await store.LoadAsync(Ct);
        world.Fs.MarkBusy(SettingsPath, blockReads: true);

        var reloaded = await store.LoadAsync(Ct);

        Assert.Equal(DefaultQuarantine, reloaded.QuarantineFolder);
        Assert.Equal([@"C:\Q1", @"C:\Q2"], reloaded.PreviousQuarantineFolders);
        Assert.Same(reloaded, store.Current);
    }

    [Fact]
    public async Task PreviousFolders_InvalidDropped_DuplicatesCollapsed_AC16()
    {
        var world = new StorageWorld().WithPreparedRoot().WithSettingsFile(
            """{"previousQuarantineFolders":["C:\\Q1", "", "relative", "c:\\q1", "E:\\Old"]}""");

        var settings = await world.CreateSettingsStore().LoadAsync(Ct);

        Assert.Equal([@"C:\Q1", @"E:\Old"], settings.PreviousQuarantineFolders);
        Assert.Equal(2, world.SettingsLog.Warnings.Count);
    }

    // ---- saving (AC-9, AC-10, AC-18, AC-19) ----

    [Fact]
    public async Task Save_FileUpdated_ChangedOnce_SnapshotReplaced_AC9()
    {
        var world = new StorageWorld();
        var store = world.CreateSettingsStore();
        var before = await store.LoadAsync(Ct);
        var events = new List<SettingsChangedEventArgs>();
        store.Changed += (_, e) => events.Add(e);

        var result = await store.SaveAsync(before with { Theme = AppTheme.System }, Ct);

        Assert.Equal(SettingsSaveResult.Saved, result);
        var e = Assert.Single(events);
        Assert.Equal(AppTheme.Dark, e.Previous.Theme);
        Assert.Equal(AppTheme.System, e.Current.Theme);
        Assert.Same(e.Current, store.Current);
        Assert.Contains("\"theme\": \"System\"", Encoding.UTF8.GetString(world.Fs.ReadAllBytes(SettingsPath)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Save_FailsBetweenTempAndReplace_OldFileAndSnapshotKept_ReloadIgnoresTemp_AC10()
    {
        var world = new StorageWorld().WithPreparedRoot().WithSettingsFile("""{"theme":"Dark"}""");
        var store = world.CreateSettingsStore();
        var before = await store.LoadAsync(Ct);
        world.Fs.InjectFault(FakeFileSystemOperation.AtomicReplace, SettingsPath, IoErrorKind.Other);

        var result = await store.SaveAsync(before with { Theme = AppTheme.Light }, Ct);
        var reloaded = await world.CreateSettingsStore().LoadAsync(Ct);

        Assert.Equal(SettingsSaveResult.WriteFailed, result);
        Assert.Same(before, store.Current);
        Assert.True(world.Fs.Exists(SettingsPath + ".tmp"));
        Assert.Equal(AppTheme.Dark, reloaded.Theme);
        Assert.Equal("""{"theme":"Dark"}""", Encoding.UTF8.GetString(world.Fs.ReadAllBytes(SettingsPath)));
    }

    [Fact]
    public async Task Save_CalledFromUiThread_WriteRunsOnAnotherThread_AC18()
    {
        var world = new StorageWorld();
        var store = world.CreateSettingsStore();
        var loaded = await store.LoadAsync(Ct);
        var writeThread = -1;
        world.Fs.OnOperation = (operation, _) =>
        {
            if (operation == FakeFileSystemOperation.AtomicWriteTemp)
            {
                writeThread = Environment.CurrentManagedThreadId;
            }
        };

        // A dedicated thread blocked on the result, as a UI thread would be: it cannot run the write itself.
        var callerThread = -1;
        var ui = new Thread(() =>
        {
            callerThread = Environment.CurrentManagedThreadId;
            store.SaveAsync(loaded with { Theme = AppTheme.Light }, Ct).GetAwaiter().GetResult();
        });
        ui.Start();
        ui.Join();

        Assert.NotEqual(-1, writeThread);
        Assert.NotEqual(callerThread, writeThread);
    }

    [Fact]
    public async Task FullFile_LoadSaveLoad_Equal_SchemaVersionWritten_AC19()
    {
        var world = new StorageWorld().WithPreparedRoot().WithSettingsFile("""
            {"schemaVersion":1,"theme":"Light","language":"ru","autoRefresh":false,"showSystemComponents":true,
             "createRestorePoint":false,"silentUninstall":true,"closeProcesses":false,"showLowConfidence":false,
             "quarantineRetentionDays":7,"permanentDeleteThresholdBytes":2147483648,"quarantineLimitBytes":21474836480,
             "quarantineFolder":"C:\\Кар","previousQuarantineFolders":["C:\\Old","\\\\srv\\share\\q"]}
            """);
        var store = world.CreateSettingsStore();

        var first = await store.LoadAsync(Ct);
        Assert.Equal(SettingsSaveResult.Saved, await store.SaveAsync(first, Ct));
        var second = await world.CreateSettingsStore().LoadAsync(Ct);

        Assert.Equal(first, second);
        Assert.Equal(@"C:\Кар", second.QuarantineFolder);
        Assert.True(second.SilentUninstall);
        var saved = Encoding.UTF8.GetString(world.Fs.ReadAllBytes(SettingsPath));
        Assert.DoesNotContain("closeProcesses", saved, StringComparison.Ordinal);
        Assert.DoesNotContain("permanentDeleteThresholdBytes", saved, StringComparison.Ordinal);
        Assert.DoesNotContain("quarantineLimitBytes", saved, StringComparison.Ordinal);
        Assert.Empty(world.SettingsLog.Warnings);
        Assert.Contains("\"schemaVersion\": 1", Encoding.UTF8.GetString(world.Fs.ReadAllBytes(SettingsPath)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SubscriberThrows_Logged_SaveStillSucceeds()
    {
        var world = new StorageWorld();
        var store = world.CreateSettingsStore();
        var loaded = await store.LoadAsync(Ct);
        store.Changed += (_, _) => throw new InvalidOperationException("boom");

        var result = await store.SaveAsync(loaded with { Theme = AppTheme.Light }, Ct);

        Assert.Equal(SettingsSaveResult.Saved, result);
        Assert.Equal(AppTheme.Light, store.Current.Theme);
        Assert.Single(world.SettingsLog.Errors);
    }

    // ---- quarantine folders (AC-11 .. AC-14, AC-17) ----

    [Fact]
    public async Task ChangeFolder_OldBecomesPrevious_AC11()
    {
        var store = new StorageWorld().CreateSettingsStore();
        var loaded = await store.LoadAsync(Ct);

        await store.SaveAsync(loaded with { QuarantineFolder = @"C:\Q2" }, Ct);

        Assert.Equal(@"C:\Q2", store.Current.QuarantineFolder);
        Assert.Equal([DefaultQuarantine], store.Current.PreviousQuarantineFolders);
    }

    [Fact]
    public async Task BackToOldFolder_NotRemovedFromPrevious_NoDuplicate_AC12()
    {
        var world = new StorageWorld().WithPreparedRoot().WithSettingsFile(
            """{"quarantineFolder":"C:\\Q2","previousQuarantineFolders":["C:\\$UninstallerQuarantine"]}""");
        var store = world.CreateSettingsStore();
        var loaded = await store.LoadAsync(Ct);

        await store.SaveAsync(loaded with { QuarantineFolder = @"c:\$uninstallerquarantine" }, Ct);

        Assert.Equal(@"c:\$uninstallerquarantine", store.Current.QuarantineFolder);
        Assert.Equal([DefaultQuarantine, @"C:\Q2"], store.Current.PreviousQuarantineFolders);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SnapshotWithShorterPreviousList_ListNotShortened_AC13(bool keepFirst)
    {
        var world = new StorageWorld().WithPreparedRoot().WithSettingsFile("""{"previousQuarantineFolders":["C:\\Q1","C:\\Q2"]}""");
        var store = world.CreateSettingsStore();
        var loaded = await store.LoadAsync(Ct);
        var passed = keepFirst ? new PathList([@"C:\Q1"]) : PathList.Empty;

        await store.SaveAsync(loaded with { PreviousQuarantineFolders = passed }, Ct);
        var reloaded = await world.CreateSettingsStore().LoadAsync(Ct);

        Assert.Equal([@"C:\Q1", @"C:\Q2"], store.Current.PreviousQuarantineFolders);
        Assert.Equal([@"C:\Q1", @"C:\Q2"], reloaded.PreviousQuarantineFolders);
    }

    [Theory]
    [InlineData(@"D:\Q")]
    [InlineData(@"\\srv\q")]
    [InlineData(@"C:\")]
    [InlineData("Q")]
    [InlineData(@"C:\a\..\b")]
    [InlineData(@"%TEMP%\q")]
    [InlineData("")]
    public async Task InvalidFolder_SaveRejected_FileAndSnapshotUnchanged_AC14(string folder)
    {
        var world = new StorageWorld();
        var store = world.CreateSettingsStore();
        var loaded = await store.LoadAsync(Ct);
        var changed = 0;
        store.Changed += (_, _) => changed++;

        var result = await store.SaveAsync(loaded with { QuarantineFolder = folder, Theme = AppTheme.Light }, Ct);

        Assert.Equal(SettingsSaveResult.InvalidQuarantineFolder, result);
        Assert.Same(loaded, store.Current);
        Assert.False(world.Fs.Exists(SettingsPath));
        Assert.Equal(0, changed);
    }

    [Fact]
    public async Task TrailingSeparatorRemoved_AC17()
    {
        var store = new StorageWorld().CreateSettingsStore();
        var loaded = await store.LoadAsync(Ct);

        await store.SaveAsync(loaded with { QuarantineFolder = @"C:\Quarantine\" }, Ct);

        Assert.Equal(@"C:\Quarantine", store.Current.QuarantineFolder);
    }

    [Fact]
    public async Task ParallelSaves_Sequential_LastWins_AllChangedFoldersKept()
    {
        var world = new StorageWorld();
        var store = world.CreateSettingsStore();
        var loaded = await store.LoadAsync(Ct);
        var order = new List<string>();
        store.Changed += (_, e) =>
        {
            lock (order)
            {
                order.Add(e.Current.QuarantineFolder);
            }
        };

        await Task.WhenAll(Enumerable.Range(1, 8).Select(i => Task.Run(() => store.SaveAsync(loaded with { QuarantineFolder = $@"C:\Q{i}" }, Ct), Ct)));
        var reloaded = await world.CreateSettingsStore().LoadAsync(Ct);

        Assert.Equal(order[^1], reloaded.QuarantineFolder);
        Assert.Equal(reloaded, store.Current);
        var expectedPrevious = order.Take(7).Prepend(DefaultQuarantine).Order(StringComparer.Ordinal);
        Assert.Equal(expectedPrevious, reloaded.PreviousQuarantineFolders.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task OutOfRangeValue_SaveThrows()
    {
        var store = new StorageWorld().CreateSettingsStore();
        var loaded = await store.LoadAsync(Ct);

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = store.SaveAsync(loaded with { QuarantineRetentionDays = 0 }, Ct); });
    }

    /// <summary>P-13 §1 (О-1 M-1): a planted "settings.json.tmp" with several hard links is never written through or deleted.</summary>
    [Fact]
    public async Task TempFileWithSeveralHardLinks_TempFileBlocked_TempKept_PathLogged()
    {
        var world = new StorageWorld().WithPreparedRoot().WithSettingsFile("{}");
        world.Fs.AddFile(SettingsPath + ".tmp", "victim").SetHardLinkCount(SettingsPath + ".tmp", 2);
        var store = world.CreateSettingsStore();
        var loaded = await store.LoadAsync(Ct);

        var result = await store.SaveAsync(loaded with { Theme = AppTheme.Light }, Ct);

        Assert.Equal(SettingsSaveResult.TempFileBlocked, result);
        Assert.Equal("victim", Encoding.UTF8.GetString(world.Fs.ReadAllBytes(SettingsPath + ".tmp")));
        Assert.Empty(world.Mutations.Removals);
        Assert.Contains(world.SettingsLog.Errors, e => e.Message.Contains(SettingsPath + ".tmp", StringComparison.OrdinalIgnoreCase));
    }
}
