using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Msi;
using Uninstaller.Core.Programs.Registry;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Uninstall;

/// <summary>F-045 on fakes only (S-17): nothing is started, the registry and Windows Installer are in memory.</summary>
public sealed class MsiUninstallMethodTests : IAsyncLifetime
{
    private const RegistryHive Hklm = RegistryHive.LocalMachine;
    private const string Code = "{11111111-2222-3333-4444-555555555555}";
    private const string OtherCode = "{99999999-2222-3333-4444-555555555555}";
    private const string MsiExec = @"C:\Windows\System32\msiexec.exe";
    private const string ProductKey = UninstallKeyBuilder.MachineRoot + @"\" + Code;
    private const string WrapperKey = UninstallKeyBuilder.MachineRoot + @"\Wrapper";

    private readonly FakeRegistry _registry = new();
    private readonly FakeFileSystem _files = new FakeFileSystem().AddFile(MsiExec).AddFile(@"C:\Suite\setup.exe");
    private readonly FakeSystemEnvironment _environment = new FakeSystemEnvironment().SetKnownFolder(KnownFolder.Windows, @"C:\Windows");
    private readonly FakeMsiInstaller _msi = new();
    private readonly FakeProcessRunner _runner = new();
    private readonly IJournal _journal = Substitute.For<IJournal>();
    private readonly List<JournalEntry> _entries = [];
    private readonly ISettingsStore _settings = Substitute.For<ISettingsStore>();
    private readonly RegistryUninstallMethod _method;
    private InstalledProgram _app = null!;
    private Action<JournalEntry> _onJournal = _ => { };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public MsiUninstallMethodTests()
    {
        UninstallKeyBuilder.Machine64(_registry, Code).Program("App", "MsiExec.exe /I" + Code).Number("WindowsInstaller", 1);
        UninstallKeyBuilder.Machine32(_registry, "Wrapper").Program("App setup", "msiexec.exe /x " + Code + " REMOVE=ALL /qb");
        _msi.Add(Code, MsiContext.Machine, new MsiProductInfo(null, null, null, null));
        _journal.WriteAsync(Arg.Any<JournalEntry>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            _entries.Add(call.Arg<JournalEntry>());
            _onJournal(call.Arg<JournalEntry>());
            return JournalWriteResult.Success;
        });
        Silent(false);
        _method = new(_files, _environment, _registry, _runner, _journal, new AutoClock(),
            NullLogger<RegistryUninstallMethod>.Instance, _settings, _msi, new FakePackageManager(), new FakePackageRemover());
    }

    public async ValueTask InitializeAsync()
    {
        _app = await LoadAsync();
        Assert.Equal(2, _app.LinkedKeys.Length);
    }

    private async Task<InstalledProgram> LoadAsync(params IProgramEnricher[] enrichers)
    {
        var reader = new RegistryUninstallReader(_registry, TestClock.Create(), new ListLogger<RegistryUninstallReader>());
        var checker = new InstallPathChecker(new(_environment, _files), _environment, _files, new ListLogger<InstallPathChecker>());
        var catalog = new ProgramCatalog([new RegistryProgramSource(reader)], enrichers, [], checker, TestClock.Create(),
            new ListLogger<ProgramCatalog>());
        await catalog.LoadAsync(Ct);
        return Assert.Single(catalog.Current.Programs);
    }

    private void AddUserProductKey(string code = Code) =>
        UninstallKeyBuilder.User(_registry, code).Program("App", "MsiExec.exe /I" + code).Number("WindowsInstaller", 1);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private void Silent(bool value) =>
        _settings.Current.Returns(new AppSettings { QuarantineFolder = @"C:\$UninstallerQuarantine", SilentUninstall = value });

    private void RemoveProductKey() => _registry.DeleteKeyTree(Hklm, RegistryView.Registry64, ProductKey);

    private void RemoveWrapperKey() => _registry.DeleteKeyTree(Hklm, RegistryView.Registry32, WrapperKey);

    private void Uninstall(bool keys = true)
    {
        _msi.Remove(Code);
        if (!keys) return;
        RemoveProductKey();
        RemoveWrapperKey();
    }

    [Fact]
    public async Task F057_AnEntryOfAProductWindowsInstallerDoesNotKnow_HasNoUninstaller_ADoubtProvesNothing()
    {
        _msi.Remove(Code);
        _msi.OtherUser = true;
        Assert.True((await _method.CheckAsync(_app, Ct)).Found);
        _msi.OtherUser = false;
        _msi.Failure = new SystemIoException(IoErrorKind.Other, "msi");
        Assert.True((await _method.CheckAsync(_app, Ct)).Found);
        _msi.Failure = null;

        var check = await _method.CheckAsync(_app, Ct);

        Assert.Equal(new UninstallerCheck(null, NativeReason.ProductNotRegistered), check);
        Assert.True(check.IsProvenAbsent);
        Assert.False(await _method.IsAvailableAsync(_app, Ct));
    }

    [Fact]
    public async Task ALauncher_IsNeverRemovedSilently()
    {
        Silent(true);

        await _method.RunAsync(_app with { Traits = ProgramTraits.Launcher }, null, Ct);

        Assert.Equal((MsiExec, "/x " + Code + " /norestart"), Assert.Single(_runner.Calls));
    }

    [Theory]
    [InlineData(false, "/x " + Code + " /norestart")]
    [InlineData(true, "/x " + Code + " /norestart /qn")]
    public async Task AC1_OneSystemMsiexecRequestWithoutWrapperArguments(bool silent, string arguments)
    {
        Silent(silent);
        Assert.True(await _method.IsAvailableAsync(_app, Ct));
        Assert.Equal(new UninstallerCheck(MsiExec, null), await _method.CheckAsync(_app, Ct));
        _runner.OnRun = (_, _) =>
        {
            Uninstall();
            return 0;
        };

        var result = await _method.RunAsync(_app, null, Ct);

        Assert.Equal(NativeOutcome.Removed, result.Outcome);
        Assert.Equal((MsiExec, arguments), Assert.Single(_runner.Calls));
        Assert.Equal(arguments, _entries[0].Data["arguments"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InspectorReportsQuietModeOnlyForAVerifiedProduct(bool silent)
    {
        Silent(silent);
        Assert.True((await _method.InspectAsync(_app, Ct)).QuietAvailable);

        RemoveWrapperKey();

        Assert.False((await _method.InspectAsync(_app, Ct)).QuietAvailable);
    }

    [Fact]
    public async Task AC1_EnrichedCatalogDataStillVerifies()
    {
        _msi.Add(Code, MsiContext.Machine, new MsiProductInfo(@"C:\Suite", null, "Vendor", "1.2.3"));
        var app = await LoadAsync(new MsiEnricher(_msi, new ListLogger<MsiEnricher>()));
        Assert.Equal("Vendor", app.Data.Publisher);

        await _method.RunAsync(app, null, Ct);

        Assert.Single(_runner.Calls);
    }

    [Theory]
    [InlineData(MsiContext.CurrentUser, true)]
    [InlineData(MsiContext.Machine, false)]
    public async Task AC2_PerUserProductWithAMachineWrapperUsesTheContextOfTheProductEntry(MsiContext registered, bool starts)
    {
        RemoveProductKey();
        AddUserProductKey();
        _msi.Remove(Code);
        _msi.Add(Code, registered, new MsiProductInfo(null, null, null, null));
        var app = await LoadAsync();
        Assert.Equal(InstallScope.Machine, app.Data.Scope); // the wrapper is the primary record

        var result = await _method.RunAsync(app, null, Ct);

        Assert.Equal(starts ? 1 : 0, _runner.Calls.Count);
        Assert.Equal(starts ? null : NativeReason.VerificationFailed, result.Reason);
    }

    /// <summary>BUG-045-01 (Audacity 4.0): the entry of the product is in HKLM, Windows Installer knows it for the current user only.</summary>
    [Fact]
    public async Task Bug045_PerUserProductWithAMachineEntryIsRemoved()
    {
        _msi.Remove(Code);
        _msi.Add(Code, MsiContext.CurrentUser, new MsiProductInfo(null, null, null, null));
        Assert.True((await _method.InspectAsync(_app, Ct)).QuietAvailable);
        _runner.OnRun = (_, _) =>
        {
            Uninstall();
            return 0;
        };

        var result = await _method.RunAsync(_app, null, Ct);

        Assert.Equal(NativeOutcome.Removed, result.Outcome);
        Assert.Equal((MsiExec, "/x " + Code + " /norestart"), Assert.Single(_runner.Calls));
    }

    [Fact]
    public async Task Bug045_ContextChangedAfterTheIntentIsJournaledStartsNothing()
    {
        _msi.Remove(Code);
        _msi.Add(Code, MsiContext.CurrentUser, new MsiProductInfo(null, null, null, null));
        _onJournal = entry =>
        {
            if (entry.Kind != JournalActionKind.UninstallerStarted) return;
            _msi.Remove(Code);
            _msi.Add(Code, MsiContext.Machine, new MsiProductInfo(null, null, null, null));
        };

        var result = await _method.RunAsync(_app, null, Ct);

        Assert.Equal(NativeReason.VerificationFailed, result.Reason);
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public async Task Bug045_AWrapperAloneDoesNotMoveTheProductToTheCurrentUser()
    {
        RemoveProductKey();
        _msi.Remove(Code);
        _msi.Add(Code, MsiContext.CurrentUser, new MsiProductInfo(null, null, null, null));

        var result = await _method.RunAsync(await LoadAsync(), null, Ct);

        Assert.Equal(NativeReason.VerificationFailed, result.Reason);
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public async Task AC2_ProductEntriesInBothHivesAreAmbiguous()
    {
        AddUserProductKey();
        var app = await LoadAsync();

        Assert.False(await _method.IsAvailableAsync(app, Ct));
        Assert.Equal(NativeReason.UnknownRegistration, (await _method.RunAsync(app, null, Ct)).Reason);
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public async Task AC1_LowerCaseProductCodeIsSentCanonically()
    {
        const string lower = "{abcdef01-2222-3333-4444-555555555555}";
        RemoveProductKey();
        RemoveWrapperKey();
        UninstallKeyBuilder.Machine64(_registry, lower).Program("App", "MsiExec.exe /I" + lower).Number("WindowsInstaller", 1);
        UninstallKeyBuilder.Machine32(_registry, "Wrapper").Program("App setup", "msiexec.exe /x " + lower);
        _msi.Add(lower, MsiContext.Machine, new MsiProductInfo(null, null, null, null));

        await _method.RunAsync(await LoadAsync(), null, Ct);

        Assert.Equal("/x " + lower.ToUpperInvariant() + " /norestart", Assert.Single(_runner.Calls).Arguments);
    }

    [Fact]
    public async Task AC1_NoSystemMsiexecMeansNotFound()
    {
        _environment.SetKnownFolder(KnownFolder.Windows, @"C:\Elsewhere");

        var result = await _method.RunAsync(_app, null, Ct);

        Assert.Equal((NativeOutcome.NotFound, NativeReason.MissingFile), (result.Outcome, result.Reason!.Value));
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public async Task AC2_RegistrationOfAnotherProductCodeIsNotRun()
    {
        var app = _app with { Registrations = [_app.Registrations[0], _app.Registrations[1] with { ProductCode = OtherCode }] };

        var result = await _method.RunAsync(app, null, Ct);

        Assert.Equal((NativeOutcome.NotFound, NativeReason.UnknownRegistration), (result.Outcome, result.Reason!.Value));
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public async Task S15_SystemComponentIsRemovedOnlyByMsiexec()
    {
        var system = _app with { Traits = ProgramTraits.System | ProgramTraits.NoLeftoverSearch };
        await _method.RunAsync(system, null, Ct);
        Assert.Equal(MsiExec, Assert.Single(_runner.Calls).Executable);
    }

    [Theory]
    [InlineData("wrapperForAnotherProduct")]
    [InlineData("wrapperRenamed")]
    [InlineData("oneKeyGone")]
    [InlineData("keyInOtherView")]
    [InlineData("registryLink")]
    [InlineData("keyReadError")]
    [InlineData("installerError")]
    [InlineData("productUnknownButKeysRemain")]
    [InlineData("productInBothContexts")]
    [InlineData("keysGoneButProductRegistered")]
    public async Task AC2_UnverifiedRegistrationStartsNothing(string change)
    {
        switch (change)
        {
            case "wrapperForAnotherProduct":
                _registry.SetValue(Hklm, RegistryView.Registry32, WrapperKey, "UninstallString",
                    RegistryValue.String("msiexec.exe /x " + OtherCode));
                break;
            case "wrapperRenamed":
                _registry.SetValue(Hklm, RegistryView.Registry32, WrapperKey, "DisplayName", RegistryValue.String("Other"));
                break;
            case "oneKeyGone":
                RemoveWrapperKey();
                break;
            case "keyInOtherView":
                RemoveWrapperKey();
                UninstallKeyBuilder.Machine64(_registry, "Wrapper").Program("App setup", "msiexec.exe /x " + Code + " REMOVE=ALL /qb");
                break;
            case "registryLink":
                _registry.ReplaceWithLink(Hklm, RegistryView.Registry32, WrapperKey, @"\REGISTRY\MACHINE\SOFTWARE\Elsewhere");
                break;
            case "keyReadError":
                _registry.InjectFault(FakeRegistryOperation.GetValue, Hklm, RegistryView.Registry32, WrapperKey,
                    IoErrorKind.AccessDenied, 10);
                break;
            case "installerError":
                _msi.Failure = new InvalidOperationException("service");
                break;
            case "productUnknownButKeysRemain":
                _msi.Remove(Code);
                break;
            case "productInBothContexts":
                _msi.Add(Code, MsiContext.CurrentUser, new MsiProductInfo(null, null, null, null));
                break;
            case "keysGoneButProductRegistered":
                RemoveProductKey();
                RemoveWrapperKey();
                break;
        }

        var result = await _method.RunAsync(_app, null, Ct);

        Assert.Equal((NativeOutcome.StartFailed, NativeReason.VerificationFailed), (result.Outcome, result.Reason!.Value));
        Assert.Empty(_runner.Calls);
        Assert.Equal(JournalActionKind.UninstallerFinished, Assert.Single(_entries).Kind);
    }

    [Fact]
    public async Task AC2_KeyOutsideTheUninstallSubkeysHasNoMethod()
    {
        var app = _app with { LinkedKeys = [_app.LinkedKeys[0], @"HKLM\" + UninstallKeyBuilder.MachineRoot] };

        Assert.False(await _method.IsAvailableAsync(app, Ct));
        Assert.Equal(NativeOutcome.NotFound, (await _method.RunAsync(app, null, Ct)).Outcome);
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public async Task AC2_ProvenAbsenceMeansAlreadyRemoved()
    {
        Uninstall();
        var result = await _method.RunAsync(_app, null, Ct);
        Assert.Equal(NativeOutcome.AlreadyRemoved, result.Outcome);
        Assert.Empty(_runner.Calls);
    }

    [Fact]
    public async Task AC2_ChangeAfterTheIntentIsJournaledStartsNothing()
    {
        _onJournal = entry =>
        {
            if (entry.Kind == JournalActionKind.UninstallerStarted) RemoveWrapperKey();
        };

        var result = await _method.RunAsync(_app, null, Ct);

        Assert.Equal(NativeReason.VerificationFailed, result.Reason);
        Assert.Empty(_runner.Calls);
    }

    [Theory]
    [InlineData(0, NativeOutcome.Unconfirmed)]
    [InlineData(1602, NativeOutcome.UserCancelled)]
    [InlineData(1603, NativeOutcome.Error)]
    [InlineData(3010, NativeOutcome.PendingReboot)]
    [InlineData(1641, NativeOutcome.PendingReboot)]
    public async Task AC3_ExitCodeWhenTheProductRemains(int code, NativeOutcome outcome)
    {
        _runner.OnRun = (_, _) => code;
        var result = await _method.RunAsync(_app, null, Ct);
        Assert.Equal((outcome, code), (result.Outcome, result.ExitCode!.Value));
        Assert.Equal(code.ToString(System.Globalization.CultureInfo.InvariantCulture), _entries[^1].Data["exitCode"]);
    }

    [Fact]
    public async Task AC3_RemovedWithRebootAfter3010()
    {
        _runner.OnRun = (_, _) =>
        {
            Uninstall();
            return 3010;
        };

        var result = await _method.RunAsync(_app, null, Ct);

        Assert.Equal(NativeOutcome.RemovedRebootRequired, result.Outcome);
        Assert.Equal("3010", _entries[^1].Data["exitCode"]);
    }

    [Fact]
    public async Task AC4_RecheckNeedsEveryKeyGoneAndStartsNothing()
    {
        _runner.OnRun = (_, _) =>
        {
            Uninstall(keys: false);
            RemoveProductKey();
            return 0;
        };
        var result = await _method.RunAsync(_app, null, Ct);
        Assert.Equal(NativeOutcome.Unconfirmed, result.Outcome);
        Assert.Equal(NativeOutcome.Unconfirmed, (await _method.RecheckAsync(result, Ct)).Outcome);

        RemoveWrapperKey();
        _msi.Failure = new InvalidOperationException("service");
        Assert.Equal(NativeOutcome.Unconfirmed, (await _method.RecheckAsync(result, Ct)).Outcome);

        _msi.Failure = null;
        Assert.Equal(NativeOutcome.Removed, (await _method.RecheckAsync(result, Ct)).Outcome);
        Assert.Single(_runner.Calls);
    }

    [Fact]
    public async Task AC4_StoppedWaitLeavesTheProcessAndIsNotSuccess()
    {
        _runner.Hold = true;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var run = _method.RunAsync(_app, null, stop.Token);
        await _runner.Waiting;
        await stop.CancelAsync();
        var result = await run;

        var again = await _method.RecheckAsync(result, Ct);

        Assert.Equal((NativeOutcome.WaitStopped, NativeOutcome.WaitStopped), (result.Outcome, again.Outcome));
        Assert.Equal(1, _runner.Alive);
        Assert.Single(_runner.Calls);
    }

    private sealed class AutoClock : TimeProvider
    {
        private readonly FakeTimeProvider _inner = TestClock.Create();

        public override long GetTimestamp() => _inner.GetTimestamp();

        public override long TimestampFrequency => _inner.TimestampFrequency;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = _inner.CreateTimer(callback, state, dueTime, period);
            _inner.Advance(dueTime);
            return timer;
        }
    }
}
