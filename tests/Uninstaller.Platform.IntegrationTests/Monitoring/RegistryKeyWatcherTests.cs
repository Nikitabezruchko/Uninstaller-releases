using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.IntegrationTests.Sandbox;
using Uninstaller.Platform.Interop;
using Uninstaller.Platform.Monitoring;

namespace Uninstaller.Platform.IntegrationTests.Monitoring;

/// <summary>F-026 AC-15, AC-16: the real notifications on the sandbox key HKCU\Software\UninstallerTests\&lt;guid&gt; only (S-17).</summary>
[Collection(RegistryLoadCollection.Name)]
public sealed class RegistryKeyWatcherTests : SandboxTestBase
{
    private RegistryKeyWatcher Watch(string subKey, ConcurrentQueue<string> signals, ConcurrentQueue<Exception>? broken = null)
    {
        var error = Advapi32.RegOpenKeyEx(new SafeRegistryHandle(Native.HkeyUsers, ownsHandle: false), Sandbox.Environment.CurrentUserSid, 0, Native.KeyNotify | Native.KeyWow64_64Key, out var root);
        Assert.Equal(0, error);
        return new RegistryKeyWatcher(root, ownsRoot: true, subKey, "HKCU\\" + subKey, () => signals.Enqueue("changed"), e => broken?.Enqueue(e));
    }

    private static async Task<bool> WaitForAsync(Func<bool> condition, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > timeout)
            {
                return false;
            }

            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        return true;
    }

    private void CreateKey(string subKey) => Sandbox.Registry.CreateKey(RegistryHive.CurrentUser, RegistryView.Registry64, subKey);

    [Fact]
    public async Task ASubkeyCreatedInTheWatchedKey_IsSignalledWithin2Seconds_AC15()
    {
        var signals = new ConcurrentQueue<string>();
        using var watcher = Watch(Sandbox.RegistryRoot, signals);

        CreateKey(Sandbox.RegistryRoot + @"\Child1");

        Assert.True(await WaitForAsync(() => !signals.IsEmpty, TimeSpan.FromSeconds(2)));
        signals.Clear();
        CreateKey(Sandbox.RegistryRoot + @"\Child1\Deep"); // the subtree is watched, and the watcher re-armed itself
        Assert.True(await WaitForAsync(() => !signals.IsEmpty, TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task DisposedWatchers_ReleaseTheirHandles_AC15()
    {
        await CycleAsync(0, 5); // warm-up: pool threads and caches are created once
        var process = Process.GetCurrentProcess();
        var deltas = new List<int>();
        for (var attempt = 0; attempt < 4 && (deltas.Count == 0 || deltas.Min() >= 10); attempt++)
        {
            process.Refresh();
            var before = process.HandleCount;
            await CycleAsync(100 * (attempt + 1), 20);
            await Task.Delay(200, TestContext.Current.CancellationToken);
            process.Refresh();
            deltas.Add(process.HandleCount - before);
        }

        // A leak is one handle per watcher or more: 20 watchers show ≥ 20 in EVERY attempt; the noise of parallel tests does not repeat.
        Assert.True(deltas.Min() < 10, $"handle growth per attempt: {string.Join(", ", deltas)}");
    }

    private async Task CycleAsync(int from, int count)
    {
        for (var i = from; i < from + count; i++)
        {
            var signals = new ConcurrentQueue<string>();
            using var watcher = Watch(Sandbox.RegistryRoot, signals);
            CreateKey(Sandbox.RegistryRoot + @"\k" + i);
            await WaitForAsync(() => !signals.IsEmpty, TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task AMissingKey_IsWatchedThroughItsAncestor_AndNeverCreated_AC16()
    {
        var uninstall = Sandbox.RegistryRoot + @"\Uninstall";
        var signals = new ConcurrentQueue<string>();
        using var watcher = Watch(uninstall, signals);

        CreateKey(Sandbox.RegistryRoot + @"\Unrelated"); // a sibling of the missing key: not news
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.True(signals.IsEmpty);
        Assert.False(Sandbox.Registry.KeyExists(RegistryHive.CurrentUser, RegistryView.Registry64, uninstall)); // the watcher did not create it

        CreateKey(uninstall);
        Assert.True(await WaitForAsync(() => !signals.IsEmpty, TimeSpan.FromSeconds(2)), "the key appeared");
        signals.Clear();

        CreateKey(uninstall + @"\NewProgram");
        Assert.True(await WaitForAsync(() => !signals.IsEmpty, TimeSpan.FromSeconds(2)), "a subkey appeared in it");
    }
}
