using System.Globalization;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Launchers;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Registry;
using Uninstaller.Core.Settings;

namespace Uninstaller.Core.Uninstall;

public sealed partial class RegistryUninstallMethod(IFileSystem files, ISystemEnvironment environment, IRegistry registry,
    IProcessRunner runner, IJournal journal, TimeProvider time, ILogger<RegistryUninstallMethod> log,
    ISettingsStore settings, IMsiInstaller msi,
    IPackageManager packages, IPackageRemover remover) : INativeUninstallMethod, IUninstallerCheck
{
    private readonly UninstallCommandParser _parser = new(files, environment);
    private int _busy;

    /// <summary>A verified command. <c>Refuse</c> repeats the verification (null — still valid); <c>Gone</c> is true only when
    /// the removal is proven.</summary>
    private sealed record Launch(ResolvedUninstallCommand Command, Func<CancellationToken, NativeResult?> Refuse, Func<bool> Gone);

    /// <summary>F-068 FR-4: the record of a launcher is merged into its own Uninstall entry and brings no key. Only the registry registrations take part here.</summary>
    private static InstalledProgram Own(InstalledProgram program) =>
        program.SourceId == RegistryProgramSource.SourceId && program.Data.LauncherRole == LauncherRole.Launcher
            ? LauncherUninstallMethod.Project(program) ?? program
            : program;

    /// <summary>The uninstaller of a launcher may delete the installed games: its own questions are never suppressed (P-71 safety C4-2).</summary>
    private bool IsSilent(InstalledProgram program) => settings.Current.SilentUninstall && !program.IsLauncher;

    public Task<bool> IsAvailableAsync(InstalledProgram program, CancellationToken ct) =>
        Task.Run(
            () =>
            {
                program = Own(program);
                return IsStore(program) ? HasPackage(program)
                    : IsMsi(program) ? CheckMsiProduct(program).Found
                    : _parser.Parse(program, out _) is null && Origin(program) is not null;
            },
            ct);

    public Task<UninstallerCheck> CheckAsync(InstalledProgram program, CancellationToken ct) =>
        Task.Run(
            async () =>
            {
                program = Own(program);
                if (IsStore(program)) return await CheckStoreAsync(program, ct).ConfigureAwait(false);
                if (IsMsi(program)) return CheckMsiProduct(program);
                var reason = _parser.Parse(program, out var command);
                return command is null || Origin(program) is null
                    ? new UninstallerCheck(null, reason ?? NativeReason.UnknownRegistration)
                    : new UninstallerCheck(command.Executable, null);
            },
            ct);

    public Task<NativeResult> RunAsync(InstalledProgram program, IProgress<UninstallerProgress>? waiting, CancellationToken ct)
    {
        var initial = new NativeResult(Guid.NewGuid(), Own(program), NativeOutcome.Busy, TimeSpan.Zero);
        if (Interlocked.Exchange(ref _busy, 1) != 0)
        {
            return Task.Run(async () => await FinishAsync(initial).ConfigureAwait(false) with { Program = program });
        }

        // Do not cancel the work item: the slot must be released even on early cancellation.
        return Task.Run(async () =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                var result = IsStore(initial.Program)
                    ? await ExecuteStoreAsync(initial, ct).ConfigureAwait(false)
                    : await ExecuteAsync(initial, waiting, ct).ConfigureAwait(false);
                return await FinishAsync(result).ConfigureAwait(false) with { Program = program };
            }
            finally
            {
                Volatile.Write(ref _busy, 0);
            }
        });
    }

    private (Launch? Launch, NativeResult? Refusal) PrepareCommand(NativeResult initial, CancellationToken ct)
    {
        var program = initial.Program;
        var reason = _parser.Parse(program, out var command);
        var origin = Origin(program);
        if (command is null || origin is null)
        {
            return (null, initial with { Outcome = NativeOutcome.NotFound, Reason = reason ?? NativeReason.UnknownRegistration });
        }

        if (Gone(origin))
        {
            return (null, initial with { Outcome = NativeOutcome.AlreadyRemoved, EntryGone = true });
        }

        var refused = initial with { Outcome = NativeOutcome.StartFailed, Reason = NativeReason.VerificationFailed };
        var plan = Verify(program, origin, forLaunch: true, ct);
        if (plan is null || plan.Normal != command)
        {
            return (null, refused);
        }

        if (IsSilent(program) && plan.Quiet is not null) command = plan.Quiet;
        return (new Launch(command, token => Verify(program, origin, forLaunch: true, token) != plan ? refused : null,
            () => Gone(origin)), null);
    }

    private async Task<NativeResult> ExecuteAsync(NativeResult initial, IProgress<UninstallerProgress>? waiting, CancellationToken ct)
    {
        var program = initial.Program;
        var (launch, refusal) = IsMsi(program) ? PrepareMsi(initial, ct) : PrepareCommand(initial, ct);
        if (launch is null)
        {
            return refusal!;
        }

        var command = launch.Command;
        ct.ThrowIfCancellationRequested();
        var started = new JournalEntry(JournalActionKind.UninstallerStarted, JournalResult.Ok)
        {
            Program = program.ForJournal(),
            OperationId = initial.OperationId,
            Target = new(JournalTargetType.FileSystem, command.Executable),
            Data = new Dictionary<string, string> { ["arguments"] = command.Arguments },
        };
        if (!await journal.TryWriteAsync(started, log).ConfigureAwait(false))
        {
            return initial with { Outcome = NativeOutcome.StartFailed, Reason = NativeReason.JournalUnavailable, EntryGone = false };
        }

        try
        {
            if (launch.Refuse(ct) is { } late)
            {
                return late;
            }

            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await FinishAsync(initial with { Outcome = NativeOutcome.UserCancelled }).ConfigureAwait(false);
            throw;
        }

        var start = time.GetTimestamp();
        TimeSpan? elapsed = null;
        try
        {
            var process = await runner.RunAsync(command.Executable, command.Arguments, waiting, ct).ConfigureAwait(false);
            elapsed = time.GetElapsedTime(start);
            var msi = IsMsi(program);
            var result = initial with
            {
                Elapsed = elapsed.Value, SystemError = process.SystemError, Executable = command.Executable, IsMsiexec = msi,
                ExecutablePath = OwnPath(command.Executable, msi), ChildrenOutlivedRoot = process.ChildrenOutlivedRoot,
            };
            switch (process.State)
            {
                case ProcessRunState.Completed when process.ExitCode is int code:
                    var gone = await PollAsync(() => Task.FromResult(launch.Gone()), ct).ConfigureAwait(false);
                    return result with { Outcome = Classify(code, gone), EntryGone = gone, ExitCode = code };
                case ProcessRunState.WaitStopped:
                    break;
                case ProcessRunState.StartFailed:
                    return result with { Outcome = NativeOutcome.StartFailed, Reason = NativeReason.SystemError, EntryGone = false };
                default:
                    return result with { Outcome = NativeOutcome.Error, Reason = NativeReason.WaitFailed, EntryGone = launch.Gone() };
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The process may still be running. Snapshot the registration, never report an exit code.
        }

        return initial with { Outcome = NativeOutcome.WaitStopped, Elapsed = elapsed ?? time.GetElapsedTime(start), EntryGone = launch.Gone() };
    }

    /// <summary>F-057 FR-5: something of Windows (rundll32, cmd) only runs what it is told to; msiexec for an MSI product is the
    /// one exception. An unknown Windows folder or a path that cannot be normalized is "no".</summary>
    private NormalizedPath? OwnPath(string executable, bool msi)
    {
        var normalizer = new PathNormalizer(environment, files);
        if (environment.GetKnownFolder(KnownFolder.Windows) is not { } folder
            || normalizer.Normalize(folder, PathInputKind.Literal).Value is not { } windows
            || normalizer.Normalize(executable, PathInputKind.Literal).Value is not { } path)
        {
            return null;
        }

        return msi || !path.IsSameOrDescendantOf(windows) ? path : null;
    }

    public async Task<NativeResult> RecheckAsync(NativeResult previous, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(previous);
        var result = await RecheckOwnAsync(previous with { Program = Own(previous.Program) }, ct).ConfigureAwait(false);
        return result with { Program = previous.Program };
    }

    private Task<NativeResult> RecheckOwnAsync(NativeResult previous, CancellationToken ct) => Task.Run(() =>
    {
        if (IsStore(previous.Program))
        {
            return RecheckStoreAsync(previous, ct);
        }

        Func<bool>? isGone = null;
        if (IsMsi(previous.Program))
        {
            if (MsiTargetOf(previous.Program) is { } target) isGone = () => MsiGone(target);
        }
        else if (Origin(previous.Program) is { } origin)
        {
            isGone = () => Gone(origin);
        }

        if (isGone is null)
        {
            throw new ArgumentException("Expected a registry uninstall.", nameof(previous));
        }

        // F-054 (P-19 decision 2): a stopped wait has no exit code — the entry alone decides.
        if (previous.Outcome == NativeOutcome.WaitStopped && previous.ExitCode is null)
        {
            var stillGone = isGone();
            return FinishAsync(previous with { Outcome = stillGone ? NativeOutcome.Removed : NativeOutcome.WaitStopped, EntryGone = stillGone });
        }

        if (previous.ExitCode is not int code)
        {
            throw new ArgumentException("Expected a completed registry uninstall.", nameof(previous));
        }

        var gone = isGone();
        return FinishAsync(previous with { Outcome = Classify(code, gone), EntryGone = gone });
    }, ct);

    private static NativeOutcome Classify(int code, bool gone) => (gone, code) switch
    {
        (true, 3010 or 1641) => NativeOutcome.RemovedRebootRequired,
        (true, _) => NativeOutcome.Removed,
        (false, 0) => NativeOutcome.Unconfirmed,
        (false, 3010 or 1641) => NativeOutcome.PendingReboot,
        (false, 1602 or 1223) => NativeOutcome.UserCancelled,
        _ => NativeOutcome.Error,
    };

    private static UninstallKeyOrigin? Origin(InstalledProgram program)
    {
        // ProgramMerger preserves priority and FillFrom takes the first non-null command.
        if (program.SourceId != RegistryProgramSource.SourceId || program.LinkedKeys.IsDefaultOrEmpty
            || program.Registrations.IsDefault || program.LinkedKeys.Length != program.Registrations.Length)
        {
            return null;
        }

        for (var i = 0; i < program.Registrations.Length; i++)
        {
            var data = program.Registrations[i];
            if (data.UninstallString is null)
            {
                continue;
            }

            if (data.UninstallString != program.Data.UninstallString || data.InstallerType != InstallerType.Unknown
                || data.WindowsInstaller || data.ProductCode is not null)
            {
                return null;
            }

            return LocateKey(data.KeyName, program.LinkedKeys[i]);
        }

        return null;
    }

    /// <summary>The direct Uninstall subkey named <paramref name="keyName"/> that physically is <paramref name="linkedKey"/>.</summary>
    internal static UninstallKeyOrigin? LocateKey(string? keyName, string linkedKey)
    {
        if (string.IsNullOrEmpty(keyName) || keyName.IndexOfAny(['\\', '\0']) >= 0)
        {
            return null;
        }

        // HKCU 32 is an alias that RegistryUninstallReader skips.
        UninstallKeyOrigin[] candidates =
        [
            new(RegistryHive.LocalMachine, RegistryView.Registry64, keyName),
            new(RegistryHive.LocalMachine, RegistryView.Registry32, keyName),
            new(RegistryHive.CurrentUser, RegistryView.Registry64, keyName),
        ];
        return candidates.SingleOrDefault(x => x.PhysicalPath.Equals(linkedKey, StringComparison.OrdinalIgnoreCase));
    }

    private bool Gone(UninstallKeyOrigin origin)
    {
        try
        {
            return !registry.KeyExists(origin.Hive, origin.View, UninstallKeyPaths.For(origin.Hive) + @"\" + origin.KeyName);
        }
        catch (SystemIoException ex)
        {
            log.LogWarning(ex, "Cannot verify uninstall entry {Key}", origin.PhysicalPath);
            return false;
        }
    }

    private async Task<bool> PollAsync(Func<Task<bool>> gone, CancellationToken ct)
    {
        var start = time.GetTimestamp();
        for (var i = 0; i <= 6; i++)
        {
            ct.ThrowIfCancellationRequested();
            var delay = TimeSpan.FromMilliseconds(i * 500) - time.GetElapsedTime(start);
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, time, ct).ConfigureAwait(false);
            }

            if (await gone().ConfigureAwait(false))
            {
                return true;
            }

            if (time.GetElapsedTime(start) >= TimeSpan.FromSeconds(3))
            {
                break;
            }
        }

        return false;
    }

    private async Task<NativeResult> FinishAsync(NativeResult result)
    {
        var data = new Dictionary<string, string>
        {
            ["outcome"] = result.Outcome.ToString(),
            ["elapsedMs"] = ((long)result.Elapsed.TotalMilliseconds).ToString(CultureInfo.InvariantCulture),
        };
        if (result.Reason is { } reason) data["reason"] = reason.ToString();
        if (result.ExitCode is int code) data["exitCode"] = code.ToString(CultureInfo.InvariantCulture);
        if (result.SystemError is int error) data["systemError"] = error.ToString(CultureInfo.InvariantCulture);
        if (result.EntryGone is bool gone) data["entryGone"] = gone ? "true" : "false";
        if (IsStore(result.Program)) AddPackage(data, result.Program);

        var status = result.Outcome switch
        {
            NativeOutcome.Error or NativeOutcome.StartFailed => JournalResult.Error,
            NativeOutcome.UserCancelled or NativeOutcome.WaitStopped => JournalResult.Cancelled,
            NativeOutcome.NotFound or NativeOutcome.AlreadyRemoved or NativeOutcome.Busy => JournalResult.Skipped,
            _ => JournalResult.Ok,
        };
        await journal.TryWriteAsync(new JournalEntry(JournalActionKind.UninstallerFinished, status)
        {
            OperationId = result.OperationId,
            Program = result.Program.ForJournal(),
            Data = data,
        }, log).ConfigureAwait(false);
        return result;
    }
}
