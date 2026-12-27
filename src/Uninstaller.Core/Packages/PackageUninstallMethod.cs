using System.Globalization;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.Core.Packages;

/// <summary>
/// F-091: removes a package through its manager. Every record of a package source is ours even when the manager is missing: otherwise the
/// next method would report "no uninstall command" and a forced removal would delete the folder behind the manager's back. The presence of
/// the package decides, never the exit code alone. Register it BEFORE the registry method. One run at a time.
/// </summary>
public sealed class PackageUninstallMethod(IEnumerable<IPackageTool> tools, IProcessRunner runner, IUnelevatedLauncher unelevated, IJournal journal,
    TimeProvider time, ILogger<PackageUninstallMethod> log) : INativeUninstallMethod, IUninstallerCheck
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    /// <summary>A process without administrator rights is not waited for: this long the package may still be there.</summary>
    public static readonly TimeSpan UnelevatedTimeout = TimeSpan.FromMinutes(5);
    private const int AbsentChecks = 2;

    private readonly IPackageTool[] _tools = [.. tools];
    private int _busy;

    public Task<bool> IsAvailableAsync(InstalledProgram program, CancellationToken ct) => Task.FromResult(ToolOf(program) is not null);

    public Task<UninstallerCheck> CheckAsync(InstalledProgram program, CancellationToken ct) => Task.Run(
        () =>
        {
            if (ToolOf(program) is not { } tool)
            {
                return new UninstallerCheck(null, NativeReason.UnsupportedSource);
            }

            var (command, refusal) = Prepare(tool, program, ct);
            return command is null ? new UninstallerCheck(null, refusal ?? NativeReason.CheckError) : new UninstallerCheck(command.Executable, null);
        },
        ct);

    public Task<NativeResult> RunAsync(InstalledProgram program, IProgress<UninstallerProgress>? waiting, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(program);
        var initial = new NativeResult(Guid.NewGuid(), program, NativeOutcome.Busy, TimeSpan.Zero);
        if (Interlocked.Exchange(ref _busy, 1) != 0)
        {
            return Task.FromResult(initial);
        }

        // The work item itself is not cancelled: the slot must be released.
        return Task.Run(async () =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                return await ExecuteAsync(initial, waiting, ct).ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref _busy, 0);
            }
        });
    }

    public Task<NativeResult> RecheckAsync(NativeResult previous, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(previous);
        var tool = ToolOf(previous.Program) ?? throw new ArgumentException("Expected a package.", nameof(previous));
        return Task.Run(
            () =>
            {
                var gone = !IsPresent(tool, previous.Program);
                return FinishAsync(previous with { Outcome = gone ? NativeOutcome.Removed : previous.Outcome, EntryGone = gone });
            },
            ct);
    }

    private IPackageTool? ToolOf(InstalledProgram program) =>
        program.Data.LauncherRole == LauncherRole.None ? _tools.FirstOrDefault(t => t.Id == program.SourceId) : null;

    private static string PackageOf(IPackageTool tool, InstalledProgram program) => program.Id.Value[(tool.Id.Length + 1)..];

    /// <summary>The package as it is now: what was shown may be gone or replaced.</summary>
    private (PackageCommand? Command, NativeReason? Refusal) Prepare(IPackageTool tool, InstalledProgram program, CancellationToken ct)
    {
        try
        {
            var id = PackageOf(tool, program);
            var package = tool.ReadPackages(ct).FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            return package is null || package.Version != program.Data.Version
                || !string.Equals(package.Folder, program.Data.InstallLocation?.Value, StringComparison.OrdinalIgnoreCase)
                ? (null, NativeReason.VerificationFailed)
                : tool.Prepare(package, ct);
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            log.LogWarning(e, "The package {Program} cannot be checked.", program.Id);
            return (null, NativeReason.CheckError);
        }
    }

    private bool IsPresent(IPackageTool tool, InstalledProgram program)
    {
        try
        {
            return tool.IsPresent(PackageOf(tool, program), program.Data.InstallLocation?.Value);
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            log.LogWarning(e, "The presence of {Program} cannot be determined; it counts as present.", program.Id);
            return true;
        }
    }

    private async Task<NativeResult> ExecuteAsync(NativeResult initial, IProgress<UninstallerProgress>? waiting, CancellationToken ct)
    {
        var program = initial.Program;
        if (ToolOf(program) is not { } tool)
        {
            return initial with { Outcome = NativeOutcome.NotFound, Reason = NativeReason.UnsupportedSource };
        }

        if (!IsPresent(tool, program))
        {
            return initial with { Outcome = NativeOutcome.AlreadyRemoved, EntryGone = true };
        }

        var (command, refusal) = Prepare(tool, program, ct);
        if (command is null)
        {
            return initial with { Outcome = NativeOutcome.NotFound, Reason = refusal, EntryGone = false };
        }

        // S-18: the journal first. Without it nothing is started.
        var started = new JournalEntry(JournalActionKind.UninstallerStarted, JournalResult.Ok)
        {
            Program = Describe(program),
            OperationId = initial.OperationId,
            Target = new(JournalTargetType.FileSystem, command.Executable),
            Data = new Dictionary<string, string> { ["arguments"] = command.Arguments, ["source"] = tool.Id },
        };
        if (!await WriteAsync(started).ConfigureAwait(false))
        {
            return initial with { Outcome = NativeOutcome.StartFailed, Reason = NativeReason.JournalUnavailable, EntryGone = false };
        }

        // The checks are repeated right before the start: the same command or none.
        if (ct.IsCancellationRequested || Prepare(tool, program, CancellationToken.None).Command != command)
        {
            var stopped = await FinishAsync(ct.IsCancellationRequested
                ? initial with { Outcome = NativeOutcome.UserCancelled, EntryGone = false }
                : initial with { Outcome = NativeOutcome.StartFailed, Reason = NativeReason.VerificationFailed, EntryGone = false }).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return stopped;
        }

        var begin = time.GetTimestamp();
        NativeResult result;
        try
        {
            result = command.Elevated
                ? await RunElevatedAsync(initial, tool, command, waiting, ct).ConfigureAwait(false)
                : await RunUnelevatedAsync(initial, tool, command, begin, waiting, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The manager may still be working; no process is touched.
            result = initial with { Outcome = NativeOutcome.WaitStopped, EntryGone = !IsPresent(tool, program) };
        }

        return await FinishAsync(result with { Elapsed = time.GetElapsedTime(begin) }).ConfigureAwait(false);
    }

    private async Task<NativeResult> RunElevatedAsync(NativeResult initial, IPackageTool tool, PackageCommand command,
        IProgress<UninstallerProgress>? waiting, CancellationToken ct)
    {
        var process = await runner.RunAsync(command.Executable, command.Arguments, waiting, ct).ConfigureAwait(false);
        var gone = !IsPresent(tool, initial.Program);
        var result = initial with { EntryGone = gone, SystemError = process.SystemError };
        return process.State switch
        {
            ProcessRunState.Completed when process.ExitCode is int code => result with { ExitCode = code, Outcome = Classify(code, gone) },
            ProcessRunState.WaitStopped => result with { Outcome = NativeOutcome.WaitStopped },
            ProcessRunState.StartFailed => result with { Outcome = NativeOutcome.StartFailed, Reason = NativeReason.PackageToolNotStarted },
            _ => result with { Outcome = NativeOutcome.Error, Reason = NativeReason.WaitFailed },
        };
    }

    private async Task<NativeResult> RunUnelevatedAsync(NativeResult initial, IPackageTool tool, PackageCommand command, long begin,
        IProgress<UninstallerProgress>? waiting, CancellationToken ct)
    {
        var start = await unelevated.StartAsync(command.Executable, command.Arguments, ct).ConfigureAwait(false);
        if (start.State != UnelevatedStartState.Started)
        {
            // Never "SystemError": that reason offers a removal without the uninstaller.
            return initial with
            {
                Outcome = NativeOutcome.StartFailed, Reason = NativeReason.PackageToolNotStarted, SystemError = start.SystemError, EntryGone = false,
            };
        }

        var absent = 0;
        while (true)
        {
            var elapsed = time.GetElapsedTime(begin);
            waiting?.Report(new(elapsed));
            if (elapsed >= UnelevatedTimeout)
            {
                return initial with { Outcome = NativeOutcome.Unconfirmed, EntryGone = false };
            }

            await Task.Delay(PollInterval, time, ct).ConfigureAwait(false);
            absent = IsPresent(tool, initial.Program) ? 0 : absent + 1;
            if (absent >= AbsentChecks)
            {
                return initial with { Outcome = NativeOutcome.Removed, EntryGone = true };
            }
        }
    }

    private static NativeOutcome Classify(int code, bool gone) => (gone, code) switch
    {
        (true, 3010 or 1641) => NativeOutcome.RemovedRebootRequired,
        (true, _) => NativeOutcome.Removed,
        (false, 0) => NativeOutcome.Unconfirmed,
        (false, 3010 or 1641) => NativeOutcome.PendingReboot,
        _ => NativeOutcome.Error,
    };

    private static JournalProgram Describe(InstalledProgram p) => new(p.DisplayName, p.Data.Version, p.Data.Publisher);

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
        var status = result.Outcome switch
        {
            NativeOutcome.Error or NativeOutcome.StartFailed => JournalResult.Error,
            NativeOutcome.WaitStopped or NativeOutcome.Unconfirmed or NativeOutcome.UserCancelled => JournalResult.Cancelled,
            _ => JournalResult.Ok,
        };
        await WriteAsync(new JournalEntry(JournalActionKind.UninstallerFinished, status)
        {
            OperationId = result.OperationId,
            Program = Describe(result.Program),
            Data = data,
        }).ConfigureAwait(false);
        return result;
    }

    private async Task<bool> WriteAsync(JournalEntry entry)
    {
        try
        {
            var write = await journal.WriteAsync(entry, CancellationToken.None).ConfigureAwait(false);
            if (write.Succeeded)
            {
                return true;
            }

            log.LogError("Cannot journal {Action}: {Error}", entry.Kind, write.Error);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Cannot journal {Action}", entry.Kind);
        }

        return false;
    }
}
