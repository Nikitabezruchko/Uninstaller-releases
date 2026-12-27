using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Uninstall.UninstallCommandParserTests;

namespace Uninstaller.Core.Tests.Uninstall;

public sealed class RegistryUninstallMethodTests
{
    private const RegistryHive Hive = RegistryHive.LocalMachine;
    private const RegistryView View = RegistryView.Registry32;
    private const string Key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\X";
    private const string Exe = @"C:\PROGRA~1\App\remove.exe";
    private readonly InstalledProgram _app = Program(Exe + " /I");
    private readonly FakeRegistry _registry = new FakeRegistry().AddKey(Hive, View, Key);
    private readonly IJournal _journal = Substitute.For<IJournal>();
    private readonly IProcessRunner _runner = Substitute.For<IProcessRunner>();
    private readonly List<JournalEntry> _entries = [];
    private readonly StepClock _clock = new();
    private readonly RegistryUninstallMethod _method;
    private readonly FakeFileSystem _files = new FakeFileSystem().AddFile(Exe).AddFile(@"C:\Suite\remove.exe");
    private readonly ISettingsStore _settings = Substitute.For<ISettingsStore>();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public RegistryUninstallMethodTests()
    {
        _journal.WriteAsync(Arg.Any<JournalEntry>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            _entries.Add(call.Arg<JournalEntry>());
            return JournalWriteResult.Success;
        });
        _registry.AddValue(Hive, View, Key, "UninstallString", RegistryValue.String(Exe + " /I"))
            .AddValue(Hive, View, Key, "QuietUninstallString", RegistryValue.String("Fallback.exe"))
            .AddValue(Hive, View, Key, "Publisher", RegistryValue.String("Vendor"))
            .AddValue(Hive, View, Key, "DisplayVersion", RegistryValue.String("2"));
        _settings.Current.Returns(new AppSettings { QuarantineFolder = @"C:\$UninstallerQuarantine" });
        _method = new(_files,
            new FakeSystemEnvironment().SetVariable("EMPTY", "").SetVariable("APP", @"C:\PROGRA~1\App"), _registry, _runner,
            _journal, _clock, NullLogger<RegistryUninstallMethod>.Instance, _settings, new FakeMsiInstaller(), new FakePackageManager(), new FakePackageRemover());
    }

    private void RemoveEntry() => _registry.DeleteKeyTree(Hive, View, Key);

    private InstalledProgram Register(string args, string? quiet = null, bool silent = true)
    {
        var command = (Exe + " " + args).TrimEnd();
        _registry.SetValue(Hive, View, Key, "UninstallString", RegistryValue.String(command));
        if (quiet is null) _registry.DeleteValue(Hive, View, Key, "QuietUninstallString");
        else _registry.SetValue(Hive, View, Key, "QuietUninstallString", RegistryValue.String(quiet));
        var data = _app.Data with { UninstallString = new RegText(command, false),
            QuietUninstallString = quiet is null ? null : new RegText(quiet, false) };
        var current = _settings.Current;
        _settings.Current.Returns(current with { SilentUninstall = silent });
        _runner.RunAsync(Exe, Arg.Any<string>(), null, _ct).Returns(new ProcessRunResult(ProcessRunState.Completed, 1603));
        return _app with { Data = data, Registrations = [data] };
    }

    [Theory]
    [InlineData(true, "/VERYSILENT /SUPPRESSMSGBOXES")]
    [InlineData(false, "")]
    public async Task VerifiedQuietCommandHasPriorityOnlyWhenEnabled(bool silent, string expected)
    {
        _registry.AddValue(Hive, View, Key, "Inno Setup: Setup Version", RegistryValue.String("6.2.0"));
        var app = Register("", Exe.ToLowerInvariant() + " /VERYSILENT /SUPPRESSMSGBOXES", silent);
        Assert.Equal(new InstallerInfo(InstallerFamily.InnoSetup, true), await _method.InspectAsync(app, _ct));
        Assert.Equal(1603, (await _method.RunAsync(app, null, _ct)).ExitCode);
        var arguments = Assert.Single(_runner.ReceivedCalls()).GetArguments();
        Assert.Equal(Exe, arguments[0]);
        Assert.Equal(expected, arguments[1]);
        Assert.Equal(expected, _entries[0].Data["arguments"]);
        Assert.Equal("1603", _entries[1].Data["exitCode"]);
    }

    [Theory]
    [InlineData(InstallerFamily.InnoSetup, "/norestart", "/norestart /VERYSILENT")]
    [InlineData(InstallerFamily.Nsis, "", "/S")]
    [InlineData(InstallerFamily.InstallShield, "-removeonly", "-removeonly /s")]
    [InlineData(InstallerFamily.Burn, "/uninstall /quiet", "/uninstall /quiet /norestart")]
    public async Task RecognizesAndCompletesOnlyCompatibleModes(InstallerFamily family, string args, string expected)
    {
        var app = Register(args);
        switch (family)
        {
            case InstallerFamily.InnoSetup:
                _registry.AddValue(Hive, View, Key, "Inno Setup: Setup Version", RegistryValue.String("6.2.0"));
                break;
            case InstallerFamily.Nsis:
                _files.WriteAllBytesAtomic(Exe, NsisStub());
                break;
            case InstallerFamily.InstallShield:
                _files.WriteAllBytesAtomic(Exe, System.Text.Encoding.Unicode.GetBytes("InstallShield Setup Launcher"));
                break;
            case InstallerFamily.Burn:
                _registry.AddValue(Hive, View, Key, "BundleCachePath", RegistryValue.String(Exe))
                    .AddValue(Hive, View, Key, "BundleVersion", RegistryValue.String("1.2.3"));
                break;
        }

        Assert.Equal(new InstallerInfo(family, true), await _method.InspectAsync(app, _ct));
        await _method.RunAsync(app, null, _ct);
        Assert.Equal(expected, Assert.Single(_runner.ReceivedCalls()).GetArguments()[1]);
    }

    private static byte[] NsisStub() => [.. new byte[512], 1, 0, 0, 0, 0xef, 0xbe, 0xad, 0xde, .. "NullsoftInst"u8, .. new byte[8]];

    [Theory]
    [InlineData(@"C:\Suite\remove.exe", false)]
    [InlineData(@"%APP%\.\REMOVE.EXE", true)]
    public async Task BurnRequiresTheNormalizedCachePathToMatchTheCommand(string cachePath, bool matches)
    {
        var app = Register("/uninstall");
        _registry.AddValue(Hive, View, Key, "BundleCachePath", RegistryValue.String(cachePath))
            .AddValue(Hive, View, Key, "BundleVersion", RegistryValue.String("1.2.3"));
        var expected = new InstallerInfo(matches ? InstallerFamily.Burn : InstallerFamily.Unknown, matches);
        Assert.Equal(expected, await _method.InspectAsync(app, _ct));
        await _method.RunAsync(app, null, _ct);
        Assert.Equal(matches ? "/uninstall /quiet /norestart" : "/uninstall", Assert.Single(_runner.ReceivedCalls()).GetArguments()[1]);
    }

    [Theory]
    [InlineData(InstallerType.Msi)]
    [InlineData(InstallerType.Store)]
    public async Task OtherMethodsNeverUseRegistryLaunch(InstallerType type)
    {
        var app = _app with { Data = _app.Data with { InstallerType = type } };
        Assert.False(await _method.IsAvailableAsync(app, _ct));
        Assert.False((await _method.InspectAsync(app, _ct)).QuietAvailable);
        await _method.RunAsync(app, null, _ct);
        Assert.Empty(_runner.ReceivedCalls());
    }

    [Theory]
    [InlineData("", false, false)]
    [InlineData("/SILENT", true, false)]
    [InlineData("", true, true)]
    public async Task RejectsForeignQuietCommandAndConflicts(string args, bool inno, bool nsis)
    {
        var app = Register(args, @"C:\Suite\remove.exe /S");
        if (inno) _registry.AddValue(Hive, View, Key, "Inno Setup: Setup Version", RegistryValue.String("6.2.0"));
        if (nsis) _files.WriteAllBytesAtomic(Exe, NsisStub());
        var info = await _method.InspectAsync(app, _ct);
        Assert.False(info.QuietAvailable);
        if (nsis) Assert.Equal(InstallerFamily.Unknown, info.Family);
        await _method.RunAsync(app, null, _ct);
        Assert.Equal(args, Assert.Single(_runner.ReceivedCalls()).GetArguments()[1]);
    }

    [Theory]
    [InlineData("UninstallString")]
    [InlineData("QuietUninstallString")]
    [InlineData("Publisher")]
    [InlineData("file")]
    [InlineData("access")]
    [InlineData("cancel")]
    public async Task RechecksAfterJournalAndNeverRetries(string change)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        var app = Register("", Exe + " /S");
        _journal.When(j => j.WriteAsync(Arg.Is<JournalEntry>(e => e.Kind == JournalActionKind.UninstallerStarted),
            Arg.Any<CancellationToken>())).Do(_ =>
        {
            switch (change)
            {
                case "file": _files.WriteAllBytesAtomic(Exe, "changed"u8.ToArray()); break;
                case "access": _registry.DenyAccess(Hive, View, Key); break;
                case "cancel": cts.Cancel(); break;
                default: _registry.SetValue(Hive, View, Key, change, RegistryValue.String("changed")); break;
            }
        });
        if (change == "cancel")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _method.RunAsync(app, null, cts.Token));
            Assert.Equal("UserCancelled", _entries[^1].Data["outcome"]);
        }
        else
        {
            var result = await _method.RunAsync(app, null, cts.Token);
            Assert.Equal(NativeReason.VerificationFailed, result.Reason);
        }
        Assert.Empty(_runner.ReceivedCalls());
    }

    [Fact]
    public async Task AvailabilityHasNoSideEffectsAndDoesNotUseQuietCommand()
    {
        Assert.True(await _method.IsAvailableAsync(_app, _ct));
        Assert.False(await _method.IsAvailableAsync(_app with { SourceId = "store" }, _ct));
        Assert.False(await _method.IsAvailableAsync(Program(null), _ct));
        Assert.Empty(_entries);
        Assert.Empty(_runner.ReceivedCalls());
    }

    [Theory]
    [InlineData("  ", NativeReason.MissingCommand)]
    [InlineData(@"C:\missing.exe", NativeReason.MissingFile)]
    [InlineData(@"C:\Suite\%EMPTY%\remove.exe", NativeReason.UnexpandedPath)]
    public async Task NotFoundHasReasonAndNoStart(string command, NativeReason reason)
    {
        var result = await _method.RunAsync(Program(command), null, _ct);
        Assert.Equal(NativeOutcome.NotFound, result.Outcome);
        Assert.Equal(reason.ToString(), Assert.Single(_entries).Data["reason"]);
        Assert.Empty(_runner.ReceivedCalls());
    }

    [Fact]
    public async Task MissingOrMismatchedKeyNeverStarts()
    {
        RemoveEntry();
        _registry.AddKey(Hive, RegistryView.Registry64, Key);
        var missing = await _method.RunAsync(_app, null, _ct);
        Assert.Null(missing.Reason);
        Assert.Equal(NativeOutcome.AlreadyRemoved, missing.Outcome);
        var mismatch = _app with { LinkedKeys = ["HKLM\\" + Key + "Y"] };
        Assert.Equal(NativeReason.UnknownRegistration, (await _method.RunAsync(mismatch, null, _ct)).Reason);
        Assert.Empty(_runner.ReceivedCalls());
    }

    [Theory]
    [InlineData(0, NativeOutcome.Removed)]
    [InlineData(5, NativeOutcome.Removed)]
    [InlineData(3010, NativeOutcome.RemovedRebootRequired)]
    public async Task MergedCommandUsesItsOwnViewAndJournalPrecedesStart(int code, NativeOutcome expected)
    {
        _registry.AddKey(Hive, RegistryView.Registry64, Key);
        var merged = _app with
        {
            LinkedKeys = ["HKLM\\" + Key, _app.LinkedKeys[0]],
            Registrations = [_app.Data with { UninstallString = null }, _app.Data],
        };
        _runner.RunAsync(Exe, "/I", Arg.Any<IProgress<UninstallerProgress>?>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            var start = Assert.Single(_entries);
            Assert.Equal(JournalActionKind.UninstallerStarted, start.Kind);
            Assert.Equal(new JournalProgram("App", "2", "Vendor"), start.Program);
            Assert.Equal(Exe, start.Target?.Path);
            Assert.Equal("/I", start.Data["arguments"]);
            RemoveEntry();
            return new ProcessRunResult(ProcessRunState.Completed, code);
        });

        var result = await _method.RunAsync(merged, null, _ct);
        Assert.Equal(expected, result.Outcome);
        Assert.Equal(_entries[0].OperationId, _entries[1].OperationId);
        Assert.Equal("true", _entries[1].Data["entryGone"]);
        Assert.Equal(code.ToString(), _entries[1].Data["exitCode"]);
    }

    [Theory]
    [InlineData(0, NativeOutcome.Unconfirmed)]
    [InlineData(1602, NativeOutcome.UserCancelled)]
    [InlineData(1223, NativeOutcome.UserCancelled)]
    [InlineData(1603, NativeOutcome.Error)]
    [InlineData(3010, NativeOutcome.PendingReboot)]
    [InlineData(1641, NativeOutcome.PendingReboot)]
    public async Task EntryInaccessibleAfterLaunchIsTreatedAsPresent(int code, NativeOutcome expected)
    {
        _runner.RunAsync(Exe, "/I", Arg.Any<IProgress<UninstallerProgress>?>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            _registry.DenyAccess(Hive, View, Key);
            return new ProcessRunResult(ProcessRunState.Completed, code);
        });
        var result = await _method.RunAsync(_app, null, _ct);
        Assert.Equal(expected, result.Outcome);
        Assert.Equal(code, result.ExitCode);
        Assert.False(result.EntryGone);
        Assert.Equal(8, _registry.CallCount(FakeRegistryOperation.KeyExists));
        Assert.Equal(TimeSpan.Zero, result.Elapsed);
    }

    [Theory]
    [InlineData(2, NativeOutcome.Removed)]
    [InlineData(3, NativeOutcome.Removed)]
    [InlineData(5, NativeOutcome.Unconfirmed)]
    public async Task DelayedRemovalAndRecheckRetainRootCode(int seconds, NativeOutcome expected)
    {
        _runner.RunAsync(Exe, "/I", Arg.Any<IProgress<UninstallerProgress>?>(), Arg.Any<CancellationToken>()).Returns(new ProcessRunResult(ProcessRunState.Completed, 0));
        using var timer = _clock.Inner.CreateTimer(_ => RemoveEntry(), null, TimeSpan.FromSeconds(seconds), Timeout.InfiniteTimeSpan);
        var result = await _method.RunAsync(_app, null, _ct);
        Assert.Equal(expected, result.Outcome);
        if (expected == NativeOutcome.Unconfirmed)
        {
            _clock.Inner.Advance(TimeSpan.FromSeconds(2));
            var check = await _method.RecheckAsync(result, _ct);
            Assert.Equal(result with { EntryGone = true, Outcome = NativeOutcome.Removed }, check);
            Assert.Single(_runner.ReceivedCalls());
            Assert.Equal("Removed", _entries.Last().Data["outcome"]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedJournalBlocksLaunch(bool throws)
    {
        _journal.WriteAsync(Arg.Any<JournalEntry>(), Arg.Any<CancellationToken>()).Returns(_ =>
            throws ? throw new IOException() : new JournalWriteResult(IoErrorKind.AccessDenied));
        var result = await _method.RunAsync(_app, null, _ct);
        Assert.Equal(NativeOutcome.StartFailed, result.Outcome);
        Assert.Equal(NativeReason.JournalUnavailable, result.Reason);
        Assert.Empty(_runner.ReceivedCalls());
    }

    [Theory]
    [InlineData(ProcessRunState.StartFailed, NativeOutcome.StartFailed)]
    [InlineData(ProcessRunState.WaitFailed, NativeOutcome.Error)]
    public async Task RecordsSystemErrorSeparately(ProcessRunState state, NativeOutcome expected)
    {
        _runner.RunAsync(Exe, "/I", Arg.Any<IProgress<UninstallerProgress>?>(), Arg.Any<CancellationToken>()).Returns(new ProcessRunResult(state, SystemError: 193));
        var result = await _method.RunAsync(_app, null, _ct);
        Assert.Equal(expected, result.Outcome);
        Assert.Null(result.ExitCode);
        Assert.Equal("193", _entries.Last().Data["systemError"]);
    }

    [Fact]
    public async Task ConcurrentRequestRejectedAndCancellationReleasesSlot()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        _runner.RunAsync(Exe, "/I", Arg.Any<IProgress<UninstallerProgress>?>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
            return new ProcessRunResult(ProcessRunState.WaitStopped);
        });
        var pending = _method.RunAsync(_app, null, stop.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), _ct);
        Assert.Equal(NativeOutcome.Busy, (await _method.RunAsync(_app, null, _ct)).Outcome);
        RemoveEntry();
        stop.Cancel();
        var result = await pending.WaitAsync(TimeSpan.FromMilliseconds(500), _ct);
        Assert.Equal(NativeOutcome.WaitStopped, result.Outcome);
        Assert.True(result.EntryGone);
        Assert.Null(result.ExitCode);
        Assert.Equal("WaitStopped", _entries.Last().Data["outcome"]);
        Assert.Equal(NativeOutcome.AlreadyRemoved, (await _method.RunAsync(_app, null, _ct)).Outcome);
        Assert.Single(_runner.ReceivedCalls());
    }

    [Theory]
    [InlineData(true, NativeOutcome.Removed)]
    [InlineData(false, NativeOutcome.WaitStopped)]
    public async Task RecheckAfterStoppedWait_DecidesByEntryOnly(bool removed, NativeOutcome expected)
    {
        var stopped = new NativeResult(Guid.NewGuid(), _app, NativeOutcome.WaitStopped, TimeSpan.FromSeconds(1), EntryGone: false);
        if (removed)
        {
            RemoveEntry();
        }

        var check = await _method.RecheckAsync(stopped, _ct);

        Assert.Equal(stopped with { Outcome = expected, EntryGone = removed }, check);
        Assert.Null(check.ExitCode);
        Assert.Equal(expected.ToString(), Assert.Single(_entries).Data["outcome"]);
        Assert.Empty(_runner.ReceivedCalls());
    }

    [Fact]
    public async Task CancelDuringPollReturnsSnapshotWithoutCode()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        _runner.RunAsync(Exe, "/I", Arg.Any<IProgress<UninstallerProgress>?>(), Arg.Any<CancellationToken>()).Returns(new ProcessRunResult(ProcessRunState.Completed, 0));
        using var timer = _clock.Inner.CreateTimer(_ => stop.Cancel(), null, TimeSpan.FromMilliseconds(250), Timeout.InfiniteTimeSpan);
        var result = await _method.RunAsync(_app, null, stop.Token);
        Assert.Equal(NativeOutcome.WaitStopped, result.Outcome);
        Assert.False(result.EntryGone);
        Assert.Null(result.ExitCode);
    }

    private sealed class StepClock : TimeProvider
    {
        internal FakeTimeProvider Inner { get; } = TestClock.Create();
        public override long GetTimestamp() => Inner.GetTimestamp();
        public override long TimestampFrequency => Inner.TimestampFrequency;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(TimeSpan.FromMilliseconds(500), dueTime);
            var timer = Inner.CreateTimer(callback, state, dueTime, period);
            Inner.Advance(dueTime);
            return timer;
        }
    }
}
