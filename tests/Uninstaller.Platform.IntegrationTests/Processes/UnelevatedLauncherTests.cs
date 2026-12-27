using Microsoft.Win32.SafeHandles;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Interop;
using Uninstaller.Platform.IntegrationTests.Sandbox;
using Uninstaller.Platform.Processes;

namespace Uninstaller.Platform.IntegrationTests.Processes;

/// <summary>P-60 (F-068 FR-8): de-elevated start. Policy and fail-closed paths on fakes; one real start of a harmless process.</summary>
public sealed class UnelevatedLauncherTests
{
    private const string Exe = @"C:\Windows\System32\cmd.exe";

    private sealed class FakeTokens(ShellTokenResult result) : IShellTokenSource
    {
        public ShellTokenResult Acquire() => result;
    }

    private sealed class FakeStarter(int? error) : IUnelevatedProcessStarter
    {
        public int Calls { get; private set; }

        public int? Start(SafeFileHandle token, string executable, string arguments)
        {
            Calls++;
            return error;
        }
    }

    [Theory]
    [InlineData(false, "S-1-5-21-1", 1, "S-1-5-21-1", 1, 0x2000, true)]
    [InlineData(true, "S-1-5-21-1", 1, "S-1-5-21-1", 1, 0x2000, false)]   // elevated shell (UAC off): refuse
    [InlineData(false, "S-1-5-21-2", 1, "S-1-5-21-1", 1, 0x2000, false)]  // other user
    [InlineData(false, "S-1-5-21-1", 2, "S-1-5-21-1", 1, 0x2000, false)]  // other session
    [InlineData(false, "", 1, "", 1, 0x2000, false)]                     // unknown user
    [InlineData(false, "S-1-5-21-1", 1, "S-1-5-21-1", 1, 0x3000, false)]  // not "elevated" by flag, but High integrity: refuse
    [InlineData(false, "S-1-5-21-1", 1, "S-1-5-21-1", 1, 0x4000, false)]  // System integrity
    public void Policy_AcceptsOnlyNonElevatedSameUserSameSession(bool elevated, string sid, int session, string ownSid, int ownSession, int rid, bool expected) =>
        Assert.Equal(expected, UnelevatedTokenPolicy.IsAcceptable(new TokenFacts(elevated, sid, session, rid), new TokenFacts(false, ownSid, ownSession)));

    [Fact]
    public async Task NoUsableToken_NeedsUnelevated_AndNothingIsStarted()
    {
        var starter = new FakeStarter(null);
        var launcher = new WindowsUnelevatedLauncher(new FakeTokens(new ShellTokenResult(null, UnelevatedStartState.NeedsUnelevated)), starter);

        var result = await launcher.StartAsync(Exe, "/c exit", CancellationToken.None);

        Assert.Equal(UnelevatedStartState.NeedsUnelevated, result.State);
        Assert.Equal(0, starter.Calls);
    }

    [Fact]
    public async Task TokenSourceThrows_NeedsUnelevated_AndNothingIsStarted()
    {
        var starter = new FakeStarter(null);
        var launcher = new WindowsUnelevatedLauncher(new ThrowingTokens(), starter);

        var result = await launcher.StartAsync(Exe, "/c exit", CancellationToken.None);

        Assert.Equal(UnelevatedStartState.NeedsUnelevated, result.State);
        Assert.Equal(0, starter.Calls);
    }

    private sealed class ThrowingTokens : IShellTokenSource
    {
        public ShellTokenResult Acquire() => throw new InvalidOperationException("boom");
    }

    [Fact]
    public void Policy_UnreadableIntegrity_IsRefused() =>
        Assert.False(UnelevatedTokenPolicy.IsAcceptable(new TokenFacts(false, "S-1-5-21-1", 1), new TokenFacts(false, "S-1-5-21-1", 1)));

    [Fact]
    public async Task SourceStartFailed_IsStartFailedWithSameError_StarterNotCalled()
    {
        var starter = new FakeStarter(null);
        var launcher = new WindowsUnelevatedLauncher(new FakeTokens(new ShellTokenResult(null, UnelevatedStartState.StartFailed, 5)), starter);

        var result = await launcher.StartAsync(Exe, "/c exit", CancellationToken.None);

        Assert.Equal(new UnelevatedStartResult(UnelevatedStartState.StartFailed, 5), result);
        Assert.Equal(0, starter.Calls);
    }

    [Fact]
    public async Task TokenWithNotStartedState_IsDisposed_StarterNotCalled()
    {
        var starter = new FakeStarter(null);
        using var token = new SafeFileHandle(0, true);
        var launcher = new WindowsUnelevatedLauncher(new FakeTokens(new ShellTokenResult(token, UnelevatedStartState.NeedsUnelevated)), starter);

        var result = await launcher.StartAsync(Exe, "/c exit", CancellationToken.None);

        Assert.Equal(UnelevatedStartState.NeedsUnelevated, result.State);
        Assert.True(token.IsClosed);
        Assert.Equal(0, starter.Calls);
    }

    [Fact]
    public async Task SuccessfulStart_DisposesToken()
    {
        using var token = new SafeFileHandle(0, true);
        var launcher = new WindowsUnelevatedLauncher(new FakeTokens(new ShellTokenResult(token, UnelevatedStartState.Started)), new FakeStarter(null));

        var result = await launcher.StartAsync(Exe, "/c exit", CancellationToken.None);

        Assert.Equal(UnelevatedStartState.Started, result.State);
        Assert.True(token.IsClosed);
    }

    [Theory]
    [InlineData(@"C:\x\a.bat")]
    [InlineData(@"\\server\share\a.exe")]
    [InlineData(@"\\?\C:\x\a.exe")]
    public async Task NotDriveExe_StartFailed(string exe)
    {
        var starter = new FakeStarter(null);
        var launcher = new WindowsUnelevatedLauncher(new ThrowingTokens(), starter);

        var result = await launcher.StartAsync(exe, "", CancellationToken.None);

        Assert.Equal(UnelevatedStartState.StartFailed, result.State);
        Assert.Equal(0, starter.Calls);
    }

    [Fact]
    public async Task NulInArguments_StartFailed()
    {
        var launcher = new WindowsUnelevatedLauncher(new ThrowingTokens(), new FakeStarter(null));

        var result = await launcher.StartAsync(Exe, "a\0b", CancellationToken.None);

        Assert.Equal(UnelevatedStartState.StartFailed, result.State);
    }

    [Fact]
    public async Task CancelledBeforeStart_IsCanceled()
    {
        var starter = new FakeStarter(null);
        var launcher = new WindowsUnelevatedLauncher(new FakeTokens(new ShellTokenResult(null, UnelevatedStartState.NeedsUnelevated)), starter);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => launcher.StartAsync(Exe, "/c exit", cts.Token));
        Assert.Equal(0, starter.Calls);
    }

    [Fact]
    public async Task StarterError_IsStartFailedWithSystemError()
    {
        var launcher = new WindowsUnelevatedLauncher(new FakeTokens(new ShellTokenResult(new SafeFileHandle(0, false), UnelevatedStartState.Started)), new FakeStarter(2));

        var result = await launcher.StartAsync(Exe, "/c exit", CancellationToken.None);

        Assert.Equal(UnelevatedStartState.StartFailed, result.State);
        Assert.Equal(2, result.SystemError);
    }

    [Theory]
    [InlineData("")]
    [InlineData("cmd.exe")]                          // not absolute: no PATH search
    [InlineData("C:\\a\" & calc & \"b.exe")]         // quote injection
    public async Task BadExecutable_StartFailed_WithoutAskingForToken(string exe)
    {
        var starter = new FakeStarter(null);
        var launcher = new WindowsUnelevatedLauncher(new ThrowingTokens(), starter);

        var result = await launcher.StartAsync(exe, "", CancellationToken.None);

        Assert.Equal(UnelevatedStartState.StartFailed, result.State);
        Assert.Equal(0, starter.Calls);
    }

    [Fact]
    public async Task RealStart_ChildIsNotElevated()
    {
        SandboxEnvironment.RequireElevation();
        if (UnelevatedNative.GetShellWindow() == 0)
        {
            Assert.Skip("No interactive shell (explorer) in this session.");
        }

        var dir = Path.Combine(Path.GetTempPath(), "uninstaller-p60-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var output = Path.Combine(dir, "groups.txt");
        try
        {
            if (output.Contains(' '))
            {
                Assert.Skip("Temp path contains spaces.");
            }

            // Harmless: only prints the integrity label of the child's own token into a file.
            // conhost --headless: no console window on the user's screen; cmd inherits conhost's token.
            var conhost = Path.Combine(System.Environment.SystemDirectory, "conhost.exe");
            var result = await new WindowsUnelevatedLauncher().StartAsync(conhost, $"--headless {Exe} /c whoami /groups /fo csv > {output}", CancellationToken.None);
            if (result.State == UnelevatedStartState.NeedsUnelevated)
            {
                Assert.Skip("Shell token is elevated or belongs to another user (UAC off / over-the-shoulder).");
            }

            Assert.Equal(UnelevatedStartState.Started, result.State);
            var text = await WaitForTextAsync(output);
            // Integrity label SIDs do not depend on the system language: Medium S-1-16-8192; High 12288; System 16384.
            Assert.Contains("S-1-16-8192", text);
            Assert.DoesNotContain("S-1-16-12288", text);
            Assert.DoesNotContain("S-1-16-16384", text);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task<string> WaitForTextAsync(string path)
    {
        for (var i = 0; i < 100; i++)
        {
            try
            {
                var text = await File.ReadAllTextAsync(path);
                if (text.Contains("S-1-16-", StringComparison.Ordinal))
                {
                    return text;
                }
            }
            catch (IOException)
            {
            }

            await Task.Delay(100);
        }

        return string.Empty;
    }
}
