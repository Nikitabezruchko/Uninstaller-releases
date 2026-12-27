using System.Globalization;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Registry;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.Core.Launchers;

/// <summary>
/// F-068 FR-8…FR-12: removes a game through its launcher, as the native method of the F-054 workflow INSTEAD of F-044. No exit code and
/// no process is tracked or killed: the provider's presence mark decides (every 1 s, two empty checks in a row = removed; 15 min = not
/// confirmed). A game with its own Uninstall entry goes to <paramref name="native"/> (F-044) with a projected program. The launcher is
/// started WITHOUT elevation. One run at a time. Register it BEFORE the registry method.
/// </summary>
public sealed class LauncherUninstallMethod(LauncherHub hub, IFileSystem files, IUnelevatedLauncher starter, IJournal journal,
    TimeProvider time, ILogger<LauncherUninstallMethod> log, INativeUninstallMethod? native = null) : INativeUninstallMethod, IUninstallerCheck
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(15);
    private const int AbsentChecks = 2;

    private readonly Lock _gate = new();
    private TaskCompletionSource? _done;
    private int _busy;

    /// <summary>The kind of removal the provider declared for the game (F-061 shows the manual-mode hint); null if not a launcher game.</summary>
    public LauncherRemovalKind? RemovalKindOf(InstalledProgram program) =>
        Identify(program) is { } id ? hub.FindGame(id.Launcher, id.Game)?.Removal?.Kind : null;

    /// <summary>FR-11 "Done": asks the running wait to check the presence mark right now. False when nothing is being waited for.</summary>
    public bool ConfirmDone()
    {
        lock (_gate)
        {
            return _done?.TrySetResult() ?? false;
        }
    }

    public async Task<bool> IsAvailableAsync(InstalledProgram program, CancellationToken ct)
    {
        if (Identify(program) is not { } id)
        {
            return false;
        }

        if (hub.FindGame(id.Launcher, id.Game)?.Removal?.Kind == LauncherRemovalKind.NativeUninstaller)
        {
            return Project(program) is { } projected && native is not null && await native.IsAvailableAsync(projected, ct).ConfigureAwait(false);
        }

        // Every other launcher game is ours even without an exe: the registry method must never run a launcher URI of its own (FR-8, FR-9).
        return true;
    }

    /// <summary>F-058 FR-4: what the run would start; the same decisions as in <see cref="ExecuteAsync"/>, nothing is started.</summary>
    public async Task<UninstallerCheck> CheckAsync(InstalledProgram program, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(program);
        if (Identify(program) is not { } id)
        {
            return new(null, NativeReason.UnsupportedSource);
        }

        if (hub.FindGame(id.Launcher, id.Game) is not { } game)
        {
            return new(null, NativeReason.UnknownRegistration); // no successful scan knows the game: nothing is certain
        }

        if (game.Removal is not { } removal)
        {
            return new(null, NativeReason.NoLauncherMethod);
        }

        if (removal.Kind == LauncherRemovalKind.NativeUninstaller)
        {
            return Project(program) is not { } projected ? new(null, NativeReason.NoLauncherMethod)
                : native is IUninstallerCheck check ? await check.CheckAsync(projected, ct).ConfigureAwait(false)
                : new(null, NativeReason.CheckError);
        }

        if (removal.Kind == LauncherRemovalKind.Command && !IsValidGameId(id.Game))
        {
            return new(null, NativeReason.InvalidGameId);
        }

        var executable = removal.Executable ?? hub.LastScan(id.Launcher)?.Executable;
        return await Task.Run(
            () =>
            {
                if (IsUsableExecutable(executable, id.Launcher))
                {
                    return new UninstallerCheck(executable, null);
                }

                try
                {
                    // An existing exe that is not trusted, or an unreadable one, is not a missing launcher.
                    return new UninstallerCheck(null,
                        string.IsNullOrWhiteSpace(executable) || (PathSyntax.IsDriveRooted(executable) && files.GetEntry(executable) is null)
                            ? NativeReason.LauncherNotFound
                            : NativeReason.VerificationFailed);
                }
                catch (SystemIoException)
                {
                    return new UninstallerCheck(null, NativeReason.CheckError);
                }
            },
            ct).ConfigureAwait(false);
    }

    public Task<NativeResult> RunAsync(InstalledProgram program, IProgress<UninstallerProgress>? waiting, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(program);
        var initial = new NativeResult(Guid.NewGuid(), program, NativeOutcome.Busy, TimeSpan.Zero);
        if (Interlocked.Exchange(ref _busy, 1) != 0)
        {
            return Task.FromResult(initial);
        }

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        return Task.Run(async () =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                return await ExecuteAsync(initial, waiting, done, ct).ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    _done = null;
                }

                Volatile.Write(ref _busy, 0);
            }
        });
    }

    public async Task<NativeResult> RecheckAsync(NativeResult previous, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(previous);
        if (Identify(previous.Program) is not { } id)
        {
            throw new ArgumentException("Expected a launcher game.", nameof(previous));
        }

        if (hub.FindGame(id.Launcher, id.Game)?.Removal?.Kind == LauncherRemovalKind.NativeUninstaller)
        {
            var projected = Project(previous.Program) ?? throw new ArgumentException("Expected a registry uninstall.", nameof(previous));
            var result = await native!.RecheckAsync(previous with { Program = projected }, ct).ConfigureAwait(false);
            return result with { Program = previous.Program };
        }

        var gone = !await IsPresentAsync(id, ct).ConfigureAwait(false);
        return await FinishAsync(previous with { Outcome = gone ? NativeOutcome.Removed : previous.Outcome, EntryGone = gone }).ConfigureAwait(false);
    }

    private async Task<NativeResult> ExecuteAsync(NativeResult initial, IProgress<UninstallerProgress>? waiting, TaskCompletionSource done, CancellationToken ct)
    {
        var program = initial.Program;
        if (Identify(program) is not { } id)
        {
            return initial with { Outcome = NativeOutcome.NotFound, Reason = NativeReason.UnsupportedSource };
        }

        var removal = hub.FindGame(id.Launcher, id.Game)?.Removal;
        if (removal?.Kind == LauncherRemovalKind.NativeUninstaller)
        {
            if (native is null || Project(program) is not { } projected)
            {
                return initial with { Outcome = NativeOutcome.NotFound, Reason = NativeReason.NoLauncherMethod };
            }

            var result = await native.RunAsync(projected, waiting, ct).ConfigureAwait(false);
            return result with { Program = program };
        }

        // FR-9 (1): the presence mark is already gone.
        if (!await IsPresentAsync(id, ct).ConfigureAwait(false))
        {
            return initial with { Outcome = NativeOutcome.AlreadyRemoved, EntryGone = true };
        }

        // FR-9 (2), FR-8: a method, a verified exe and a command built only from the template and the validated id.
        if (removal is null)
        {
            return initial with { Outcome = NativeOutcome.NotFound, Reason = NativeReason.NoLauncherMethod };
        }

        string arguments = string.Empty;
        if (removal.Kind == LauncherRemovalKind.Command)
        {
            if (!IsValidGameId(id.Game))
            {
                log.LogWarning("Launcher game id of {Launcher} is not a safe identifier; no command is built.", id.Launcher);
                return initial with { Outcome = NativeOutcome.NotFound, Reason = NativeReason.InvalidGameId };
            }

            arguments = (removal.ArgumentsTemplate ?? string.Empty).Replace("{id}", id.Game, StringComparison.Ordinal);
        }

        var executable = removal.Executable ?? hub.LastScan(id.Launcher)?.Executable;
        if (!IsUsableExecutable(executable, id.Launcher))
        {
            return initial with { Outcome = NativeOutcome.NotFound, Reason = NativeReason.LauncherNotFound };
        }

        // S-18: the journal first. Without it nothing is started.
        var started = new JournalEntry(JournalActionKind.UninstallerStarted, JournalResult.Ok)
        {
            Program = Describe(program),
            OperationId = initial.OperationId,
            Target = new(JournalTargetType.FileSystem, executable!),
            Data = new Dictionary<string, string>
            {
                ["arguments"] = arguments,
                ["launcher"] = id.Launcher,
                ["game"] = id.Game,
                ["mode"] = removal.Kind.ToString(),
            },
        };
        if (!await WriteAsync(started).ConfigureAwait(false))
        {
            return initial with { Outcome = NativeOutcome.StartFailed, Reason = NativeReason.JournalUnavailable, EntryGone = false };
        }

        var begin = time.GetTimestamp();
        NativeResult result2;
        try
        {
            result2 = await StartAndWaitAsync(initial, id, executable!, arguments, begin, waiting, done, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cancelled before or while starting: the launcher may be running; no process is touched.
            result2 = initial with { Outcome = NativeOutcome.WaitStopped, Elapsed = time.GetElapsedTime(begin), EntryGone = false };
        }

        return await FinishAsync(result2).ConfigureAwait(false);
    }

    private async Task<NativeResult> StartAndWaitAsync(NativeResult initial, (string Launcher, string Game) id, string executable, string arguments,
        long begin, IProgress<UninstallerProgress>? waiting, TaskCompletionSource done, CancellationToken ct)
    {
        UnelevatedStartResult start;
        try
        {
            start = await starter.StartAsync(executable, arguments, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogError(e, "The launcher of {Launcher} could not be started.", id.Launcher);
            return initial with { Outcome = NativeOutcome.StartFailed, Reason = NativeReason.SystemError, EntryGone = false, Elapsed = time.GetElapsedTime(begin) };
        }

        switch (start.State)
        {
            case UnelevatedStartState.NeedsUnelevated:
                return initial with { Outcome = NativeOutcome.StartFailed, Reason = NativeReason.UnelevatedRequired, EntryGone = false, Elapsed = time.GetElapsedTime(begin) };
            case UnelevatedStartState.StartFailed:
                return initial with
                {
                    Outcome = NativeOutcome.StartFailed, Reason = NativeReason.SystemError, SystemError = start.SystemError,
                    EntryGone = false, Elapsed = time.GetElapsedTime(begin),
                };
        }

        lock (_gate)
        {
            _done = done; // R1-6: "Done" exists only from the start of the wait
        }

        var absent = 0;
        while (true)
        {
            var elapsed = time.GetElapsedTime(begin);
            waiting?.Report(new(elapsed));
            if (elapsed >= Timeout)
            {
                return initial with { Outcome = NativeOutcome.Unconfirmed, Elapsed = elapsed, EntryGone = false };
            }

            using var tick = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var delay = Task.Delay(PollInterval, time, tick.Token);
            var first = await Task.WhenAny(delay, done.Task).ConfigureAwait(false);
            await tick.CancelAsync().ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                return initial with { Outcome = NativeOutcome.WaitStopped, Elapsed = time.GetElapsedTime(begin), EntryGone = false };
            }

            if (first == done.Task)
            {
                // FR-11 "Done": one immediate check decides.
                var gone = !await IsPresentAsync(id, ct).ConfigureAwait(false);
                return initial with { Outcome = gone ? NativeOutcome.Removed : NativeOutcome.Unconfirmed, Elapsed = time.GetElapsedTime(begin), EntryGone = gone };
            }

            absent = await IsPresentAsync(id, ct).ConfigureAwait(false) ? 0 : absent + 1;
            if (absent >= AbsentChecks)
            {
                return initial with { Outcome = NativeOutcome.Removed, Elapsed = time.GetElapsedTime(begin), EntryGone = true };
            }
        }
    }

    private async Task<bool> IsPresentAsync((string Launcher, string Game) id, CancellationToken ct)
    {
        if (hub.Provider(id.Launcher) is not { } provider)
        {
            return true;
        }

        try
        {
            return await provider.IsPresentAsync(id.Game, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Unknown is never "removed".
            log.LogWarning(e, "The presence of a game of {Launcher} cannot be determined; it counts as present.", id.Launcher);
            return true;
        }
    }

    private static (string Launcher, string Game)? Identify(InstalledProgram program)
    {
        var data = program.Data;
        return data is { LauncherRole: LauncherRole.Game or LauncherRole.Application, LauncherId: { Length: > 0 } launcher, LauncherGameId: { Length: > 0 } game }
            ? (launcher, game)
            : null;
    }

    /// <summary>FR-8: only [A-Za-z0-9_.-], 1…64 characters.</summary>
    internal static bool IsValidGameId(string id) =>
        id.Length is >= 1 and <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-');

    private static readonly HashSet<string> SystemHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd.exe", "powershell.exe", "pwsh.exe", "rundll32.exe", "msiexec.exe", "mshta.exe", "wscript.exe", "cscript.exe", "regsvr32.exe", "explorer.exe",
    };

    /// <summary>R1-3: an absolute .exe that is a system script host never; it must be the launcher exe or lie in the launcher folder or a library.</summary>
    private bool IsOwnedByLauncher(string path, string launcher)
    {
        var scan = hub.LastScan(launcher);
        if (scan is null)
        {
            return false;
        }

        // P-52 safety O-3 (F-069): a folder that is broad (a volume root, Program Files, Windows, the profile…) owns no exe: a protective-only
        // data root or an odd InstallDir must not let an exe of another program run (without elevation, but still).
        static bool Inside(string path, string? folder) =>
            !string.IsNullOrWhiteSpace(folder) && !IsBroadFolder(folder) && path.StartsWith(folder.TrimEnd('\\', '/') + @"\", StringComparison.OrdinalIgnoreCase);

        return string.Equals(path, scan.Executable, StringComparison.OrdinalIgnoreCase)
            || Inside(path, scan.InstallFolder)
            || (scan.LibraryRoots ?? []).Any(r => Inside(path, r))
            || (scan.DataRoots ?? []).Any(r => Inside(path, r));
    }

    /// <summary>A volume root, a folder right under it (Program Files, ProgramData, Users…), anything in Windows, a user profile folder
    /// or its AppData\Local|Roaming|LocalLow. Not a path of one launcher.</summary>
    internal static bool IsBroadFolder(string folder)
    {
        var parts = folder.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        // UNC, \\?\ and other non drive-rooted forms are never "one launcher folder"; 8.3 names (~) are not trusted either.
        if (parts.Length <= 1 || !PathSyntax.IsDriveRooted(folder) || parts.Any(p => p.Contains('~') || p.Contains('?'))
            || parts[1].Equals("Windows", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (parts.Length == 2)
        {
            return parts[1] is { } top && (top.Equals("Program Files", StringComparison.OrdinalIgnoreCase)
                || top.Equals("Program Files (x86)", StringComparison.OrdinalIgnoreCase) || top.Equals("ProgramData", StringComparison.OrdinalIgnoreCase)
                || top.Equals("Users", StringComparison.OrdinalIgnoreCase) || top.Equals("Temp", StringComparison.OrdinalIgnoreCase));
        }

        if (parts.Length == 3 && parts[1].StartsWith("Program Files", StringComparison.OrdinalIgnoreCase)
            && (parts[2].Equals("Common Files", StringComparison.OrdinalIgnoreCase) || parts[2].Equals("WindowsApps", StringComparison.OrdinalIgnoreCase)
                || parts[2].Equals("Windows NT", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (parts[1].Equals("Users", StringComparison.OrdinalIgnoreCase))
        {
            return parts.Length <= 3 || (parts.Length <= 5 && parts[3].Equals("AppData", StringComparison.OrdinalIgnoreCase))
                || (parts.Length == 4 && (parts[3].Equals("Documents", StringComparison.OrdinalIgnoreCase) || parts[3].Equals("Desktop", StringComparison.OrdinalIgnoreCase)
                    || parts[3].Equals("Downloads", StringComparison.OrdinalIgnoreCase)));
        }

        return false;
    }

    private bool IsUsableExecutable(string? path, string launcher)
    {
        if (string.IsNullOrWhiteSpace(path) || !PathSyntax.IsDriveRooted(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || path.Split('\\', '/').Any(s => s is "." or ".." || SystemHosts.Contains(s)) || !IsOwnedByLauncher(path, launcher))
        {
            return false;
        }

        try
        {
            return files.GetEntry(path) is { IsDirectory: false };
        }
        catch (SystemIoException)
        {
            return false;
        }
    }

    /// <summary>The registry registrations only, so F-044 sees the shape it expects (LinkedKeys pair with Registrations).</summary>
    internal static InstalledProgram? Project(InstalledProgram program)
    {
        var keys = program.LinkedKeys.IsDefault ? 0 : program.LinkedKeys.Length;
        if (keys == 0 || program.Registrations.IsDefault || program.Registrations.Length < keys
            || program.Registrations.Take(keys).Any(r => r.LauncherRole != LauncherRole.None))
        {
            return null;
        }

        return program with { SourceId = RegistryProgramSource.SourceId, Registrations = [.. program.Registrations.Take(keys)] };
    }

    private static JournalProgram Describe(InstalledProgram p) => new(p.DisplayName, p.Data.Version, p.Data.Publisher);

    private async Task<NativeResult> FinishAsync(NativeResult result)
    {
        var data = new Dictionary<string, string>
        {
            ["outcome"] = result.Outcome.ToString(),
            ["elapsedMs"] = ((long)result.Elapsed.TotalMilliseconds).ToString(CultureInfo.InvariantCulture),
        };
        if (result.Reason is { } reason) data["reason"] = reason.ToString();
        if (result.SystemError is int error) data["systemError"] = error.ToString(CultureInfo.InvariantCulture);
        if (result.EntryGone is bool gone) data["entryGone"] = gone ? "true" : "false";
        var status = result.Outcome switch
        {
            NativeOutcome.Error or NativeOutcome.StartFailed => JournalResult.Error,
            NativeOutcome.WaitStopped or NativeOutcome.Unconfirmed => JournalResult.Cancelled,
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
