using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Store;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Uninstall;

/// <summary>F-046 on fakes only (S-17): no package is ever removed.</summary>
public sealed class StoreUninstallMethodTests : IAsyncLifetime
{
    private const string Family = "Contoso.App_8wekyb3d8bbwe";
    private const string FullName = "Contoso.App_1.0.0.0_x64__8wekyb3d8bbwe";
    private const string NewFullName = "Contoso.App_2.0.0.0_x64__8wekyb3d8bbwe";

    private readonly FakePackageManager _packages = new();
    private readonly FakePackageRemover _remover = new();
    private readonly FakeProcessRunner _runner = new();
    private readonly IJournal _journal = Substitute.For<IJournal>();
    private readonly List<JournalEntry> _entries = [];
    private readonly RegistryUninstallMethod _method;
    private InstalledProgram _app = null!;
    private Action<JournalEntry> _onJournal = _ => { };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public StoreUninstallMethodTests()
    {
        _journal.WriteAsync(Arg.Any<JournalEntry>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            _entries.Add(call.Arg<JournalEntry>());
            _onJournal(call.Arg<JournalEntry>());
            return JournalWriteResult.Success;
        });
        _packages.Entries = [Entry()];
        _method = new(new FakeFileSystem(), new FakeSystemEnvironment(), new FakeRegistry(), _runner, _journal, new AutoClock(),
            NullLogger<RegistryUninstallMethod>.Instance, Substitute.For<ISettingsStore>(), new FakeMsiInstaller(), _packages, _remover);
    }

    public async ValueTask InitializeAsync()
    {
        var environment = new FakeSystemEnvironment();
        var files = new FakeFileSystem();
        var checker = new InstallPathChecker(new(environment, files), environment, files, new ListLogger<InstallPathChecker>());
        var catalog = new ProgramCatalog([new StoreProgramSource(_packages, TestClock.Create(), NullLogger<StoreProgramSource>.Instance)],
            [], [], checker, TestClock.Create(), new ListLogger<ProgramCatalog>());
        await catalog.LoadAsync(Ct);
        _app = Assert.Single(catalog.Current.Programs);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static PackageEntry Entry(string fullName = FullName, string version = "1.0.0.0",
        PackageSignature signature = PackageSignature.Store, PackageHealth health = PackageHealth.Ok) =>
        new(new PackageInfo(fullName, "Contoso.App", Family, "CN=Contoso", Version.Parse(version), PackageArchitecture.X64,
            PackageKind.Main, signature, health, "Contoso App", "Contoso", null, null, null), fullName, null);

    private Task<NativeResult> Run(CancellationToken? ct = null) => _method.RunAsync(_app, null, ct ?? Ct);

    private void RemoveFromRegistration() => _remover.OnRemove = _ => _packages.Entries = [];

    [Fact]
    public void AC1_TheRemoverCanNameNothingButOnePackage()
    {
        var method = Assert.Single(typeof(IPackageRemover).GetMethods());

        Assert.Equal([typeof(string), typeof(CancellationToken)], method.GetParameters().Select(p => p.ParameterType));
    }

    [Fact]
    public async Task AC1_OneRequestForTheExactFullName_AndTheJournalNamesThePackage()
    {
        RemoveFromRegistration();

        Assert.True(await _method.IsAvailableAsync(_app, Ct));
        Assert.Equal(FullName, (await _method.CheckAsync(_app, Ct)).Executable);
        var result = await Run();

        Assert.Equal((NativeOutcome.Removed, (bool?)true), (result.Outcome, result.EntryGone));
        Assert.Equal([FullName], _remover.Requests);
        Assert.Empty(_runner.Calls); // FR-1: never a command
        Assert.Equal([JournalActionKind.UninstallerStarted, JournalActionKind.UninstallerFinished], _entries.Select(e => e.Kind));
        Assert.All(_entries, e => Assert.Equal((Family, FullName), (e.Data!["packageFamilyName"], e.Data["packageFullName"])));
    }

    public static TheoryData<string, NativeReason> Refusals => new()
    {
        { "updated", NativeReason.PackageChanged },
        { "system", NativeReason.PackageProtected },
        { "blocklist", NativeReason.PackageProtected },
        { "offline", NativeReason.PackageUnavailable },
        { "servicing", NativeReason.PackageStateUnknown },
        { "readFailure", NativeReason.PackageStateUnknown },
        { "policyFailure", NativeReason.PackageStateUnknown },
        { "unreadableEntry", NativeReason.PackageStateUnknown },
        { "unnamedEntry", NativeReason.PackageStateUnknown }, // nothing of the family: still not "already removed"
    };

    private void Change(string change)
    {
        var failure = new SystemIoException(IoErrorKind.Other, "PackageManager", "fail");
        switch (change)
        {
            case "updated": _packages.Entries = [Entry(NewFullName, "2.0.0.0")]; break;
            case "system": _packages.Entries = [Entry(signature: PackageSignature.System)]; break;
            case "blocklist": _packages.Blocked.Add(Family); break;
            case "offline": _packages.Entries = [Entry(health: PackageHealth.Unavailable)]; break;
            case "servicing": _packages.Entries = [Entry(health: PackageHealth.Servicing)]; break;
            case "readFailure": _packages.Failure = failure; break;
            case "policyFailure": _packages.BlockedFailure = failure; break;
            case "unreadableEntry": _packages.Entries = [Entry(), new(null, NewFullName, "fail")]; break;
            case "unnamedEntry": _packages.Entries = [new(null, null, "fail")]; break;
        }
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task AC2_ChangedOrUnclearPackage_SendsNoRequest(string change, NativeReason reason)
    {
        Change(change);

        var check = await _method.CheckAsync(_app, Ct);
        var result = await Run();

        Assert.Equal((null, reason), (check.Executable, check.Reason));
        Assert.Equal((NativeOutcome.StartFailed, reason), (result.Outcome, result.Reason));
        Assert.Empty(_remover.Requests);
    }

    [Fact]
    public async Task AC2_ChangeAfterTheJournalEntry_IsRefusedBeforeTheRequest()
    {
        _onJournal = e =>
        {
            if (e.Kind == JournalActionKind.UninstallerStarted) Change("offline");
        };

        var result = await Run();

        Assert.Equal((NativeOutcome.StartFailed, NativeReason.PackageUnavailable), (result.Outcome, result.Reason));
        Assert.Empty(_remover.Requests);
    }

    [Fact]
    public async Task AC2_OnlyAProvenlyAbsentFamily_IsAlreadyRemoved()
    {
        _packages.Entries = [new(null, "Other.App_1.0.0.0_x64__8wekyb3d8bbwe", "fail")]; // cannot be this family

        var result = await Run();

        Assert.Equal((NativeOutcome.AlreadyRemoved, (bool?)true), (result.Outcome, result.EntryGone));
        Assert.Empty(_remover.Requests);
    }

    [Fact]
    public async Task AC3_SuccessWithTheFamilyStillRegistered_IsUnconfirmed_AndRecheckOnlyReads()
    {
        var result = await Run();
        Assert.Equal((NativeOutcome.Unconfirmed, (bool?)false), (result.Outcome, result.EntryGone));

        _packages.Failure = new SystemIoException(IoErrorKind.Other, "PackageManager", "fail");
        Assert.Equal(NativeOutcome.Unconfirmed, (await _method.RecheckAsync(result, Ct)).Outcome);

        _packages.Failure = null;
        _packages.Entries = [];
        Assert.Equal(NativeOutcome.Removed, (await _method.RecheckAsync(result, Ct)).Outcome);
        Assert.Single(_remover.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AC3_FailedOperation_IsNeverASuccess_AndTheCodeIsJournaled(bool throws)
    {
        const int code = unchecked((int)0x80073CFA);
        RemoveFromRegistration(); // even with the registration gone
        if (throws) _remover.Failure = new System.Runtime.InteropServices.COMException("fail", code);
        else _remover.Result = new(false, code);

        var result = await Run();
        var rechecked = await _method.RecheckAsync(result, Ct);

        Assert.Equal((NativeOutcome.Error, (int?)code), (result.Outcome, result.SystemError));
        Assert.Equal(NativeOutcome.Error, rechecked.Outcome);
        Assert.Equal(JournalResult.Error, _entries[1].Result);
        Assert.Equal(code.ToString(System.Globalization.CultureInfo.InvariantCulture), _entries[1].Data!["systemError"]);
        Assert.Single(_remover.Requests);
    }

    [Fact]
    public async Task AC3_CancelBeforeTheRequest_SendsNothing()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _onJournal = e =>
        {
            if (e.Kind == JournalActionKind.UninstallerStarted) cancel.Cancel();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(cancel.Token));

        Assert.Empty(_remover.Requests);
        Assert.Equal(JournalResult.Cancelled, _entries[^1].Result);
    }

    [Fact]
    public async Task AC3_CancelNoticedBeforeSending_IsNotAStoppedWait()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _remover.OnRemove = _ => cancel.Cancel();
        _remover.Failure = new PackageRemovalNotSentException(cancel.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(cancel.Token));

        Assert.Equal(JournalResult.Cancelled, _entries[^1].Result);
        Assert.Equal(nameof(NativeOutcome.UserCancelled), _entries[^1].Data!["outcome"]);
    }

    [Fact]
    public async Task AC3_CancelAfterTheRequest_StopsWaiting_WithoutASecondRequest()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _remover.Hold();
        _remover.OnRemove = _ => cancel.Cancel();

        var result = await Run(cancel.Token);
        var still = await _method.RecheckAsync(result, Ct);
        _packages.Entries = [];
        var gone = await _method.RecheckAsync(still, Ct);

        Assert.Equal(NativeOutcome.WaitStopped, result.Outcome);
        Assert.Equal(JournalResult.Cancelled, _entries[1].Result);
        Assert.Equal((NativeOutcome.WaitStopped, NativeOutcome.Removed), (still.Outcome, gone.Outcome));
        Assert.Single(_remover.Requests);
        _remover.Release();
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
